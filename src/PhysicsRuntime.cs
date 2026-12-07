using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Game.ClientState.Objects.Types;
using NativeActor = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace EarTailPhysics;

public unsafe sealed class PhysicsRuntime : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void JobDelegate(nint module, nint updater);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void WindDelegate(nint controller, nint actor, nint draw, float delta, byte flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void LoadDelegate(nint module, nint resource, uint slot);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UnloadDelegate(nint module, uint slot);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint RefDelegate(nint resource, nint unused, int unused2);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ushort BoneDelegate(nint skeleton, byte* name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void PoseDelegate(nint chain, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FinalizeDelegate(nint chain, byte fixedLength, float blend);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ConstraintDelegate(nint chain, nint context, byte flags);

    private readonly IObjectTable objects;
    private readonly CharacterSampler characters;
    internal CharacterFrame Nearby => characters.Frame;
    public long CharacterCorrections => contacts == null ? 0 : Interlocked.Read(ref contacts.CharacterCorrections);
    internal bool PublishCharacter(string key, Vector3 a, Vector3 b, float radius) => Supported && !disposed
        && Volatile.Read(ref settings).CharacterCollision && characters.Proxies.Update(key, a, b, radius, Now);
    private readonly IClientState client;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ICondition conditions;
    private readonly IdleMotion idleMotion = new();
    private IdleMotionFrame idleFrame = IdleMotionFrame.Empty;
    private IdleMotionBindings idleBindings = IdleMotionBindings.Empty;
    private Hook<ConstraintDelegate>? constraintHook;
    private bool idleFailed;
    private long idleTargetUpdates;
    private Hook<JobDelegate>? jobHook;
    private Hook<WindDelegate>? windHook;
    private Hook<PoseDelegate>? poseHook;
    private Hook<FinalizeDelegate>? finalizeHook;
    private Hook<LoadDelegate>? loadHook;
    private Hook<UnloadDelegate>? unloadHook;
    private PhysicsResourceSlots? slots;
    private BoneDelegate? findBone;
    private Settings settings;
    private int generation = 1;
    private int appliedGeneration;
    private nint currentModule, currentSkeleton, currentHandle, currentVector, currentFirstSimulator;
    private nint localDraw, bgModule, contactChain;
    private bool inPose, usingPoseCopy;
    private DescriptorBuilder? view;
    private SceneContacts.State? contactState;
    private SceneContacts? contacts;
    private CollisionPreview? preview;
    private bool previewVisible;
    private bool failed, disposed;
    private bool contactsFailed;
    public string Status { get; private set; } = "等待角色物理更新";
    public bool Supported { get; }
    public long Queries => contacts == null ? 0 : Interlocked.Read(ref contacts.Queries);
    public long Contacts => contacts == null ? 0 : Interlocked.Read(ref contacts.Contacts);
    public long SceneHits => contacts == null ? 0 : Interlocked.Read(ref contacts.SceneHits);
    public long GroundHits => contacts == null ? 0 : Interlocked.Read(ref contacts.GroundHits);
    public long InvalidHits => contacts == null ? 0 : Interlocked.Read(ref contacts.InvalidHits);
    public long TriangleNormals => contacts == null ? 0 : Interlocked.Read(ref contacts.TriangleNormals);
    public long Rebuilds { get; private set; }
    private long windCallbacks, jobCallbacks, localWindCallbacks, localJobCallbacks, tailPoseCallbacks;
    public long WindCallbacks => Interlocked.Read(ref windCallbacks);
    public long JobCallbacks => Interlocked.Read(ref jobCallbacks);
    public long LocalWindCallbacks => Interlocked.Read(ref localWindCallbacks);
    public long LocalJobCallbacks => Interlocked.Read(ref localJobCallbacks);
    public long TailPoseCallbacks => Interlocked.Read(ref tailPoseCallbacks);
    public bool LocalCharacterFound => Volatile.Read(ref localDraw) != 0;
    public bool SceneAvailable => Volatile.Read(ref bgModule) != 0;
    public string GroupStatus { get; private set; } = "基础物理组等待读取";
    public string TailStatus { get; private set; } = "等待尾链绑定";
    public float TailWind { get; private set; }
    public bool TailSimulating { get; private set; }
    public string ContactStatus => contactState?.LastResult ?? "等待尾链绑定";
    public float PoseOffset => contactState?.PoseOffset ?? float.NaN;
    public string IdleStatus => idleFailed ? "随机动作已暂停：请重新应用设置" : Volatile.Read(ref idleFrame).Status;
    public long IdleEvents => idleMotion.Events;
    public long IdleTargetUpdates => Interlocked.Read(ref idleTargetUpdates);
    public CollisionPreview? Preview => Volatile.Read(ref preview);
    public void SetPreviewVisible(bool visible) => Volatile.Write(ref previewVisible, visible);

    public PhysicsRuntime(Settings settings, IObjectTable objects, IClientState client, IFramework framework,
        IGameInteropProvider interop, IPluginLog log, ICondition conditions)
    {
        characters = new(objects);
        this.settings = settings.Snapshot(); this.objects = objects; this.client = client;
        this.framework = framework; this.log = log; this.conditions = conditions;
        var main = Process.GetCurrentProcess().MainModule ?? throw new InvalidOperationException("Process image unavailable");
        using var file = File.OpenRead(main.FileName);
        var hash = Convert.ToHexStringLower(SHA256.HashData(file));
        var build = ClientBuild.FromHash(hash);
        if (build == null)
        {
            Status = "当前客户端尚未适配，物理接管已停用（支持国服 2026.11.03、2026.11.25）";
            log.Warning("EarTailPhysics unsupported executable SHA256: {Hash}", hash);
            return;
        }
        var b = main.BaseAddress;
        var addRef = Marshal.GetDelegateForFunctionPointer<RefDelegate>(b + build.AddRef);
        var release = Marshal.GetDelegateForFunctionPointer<RefDelegate>(b + build.Release);
        findBone = Marshal.GetDelegateForFunctionPointer<BoneDelegate>(b + build.FindBone);
        contacts = new SceneContacts(b + build.Ray, b + build.Sweep);
        try
        {
            // This per-character callback feeds native environment wind before physics jobs.
            // It provides a second, earlier entry instead of relying solely on CreateJobData.
            windHook = interop.HookFromAddress<WindDelegate>(b + build.Wind, OnWind);
            jobHook = interop.HookFromAddress<JobDelegate>(b + build.Jobs, OnCreateJobs);
            poseHook = interop.HookFromAddress<PoseDelegate>(b + build.Pose, OnPose);
            finalizeHook = interop.HookFromAddress<FinalizeDelegate>(b + build.FinalizePose, OnFinalize);
            constraintHook = interop.HookFromAddress<ConstraintDelegate>(b + build.Constraints, OnConstraints);
            loadHook = interop.HookFromAddress<LoadDelegate>(b + build.Load, (m, h, s) => slots!.GameLoad(m, h, s));
            unloadHook = interop.HookFromAddress<UnloadDelegate>(b + build.Unload, (m, s) => slots!.GameUnload(m, s));
            slots = new PhysicsResourceSlots(h => addRef(h, 0, 0), h => release(h, 0, 0),
                (m, h, s) => loadHook.Original(m, h, s), (m, s) => unloadHook.Original(m, s), OnDetached);
            unloadHook.Enable(); loadHook.Enable();
            finalizeHook.Enable(); poseHook.Enable(); constraintHook.Enable(); jobHook.Enable(); windHook.Enable();
            framework.Update += OnFramework;
            Supported = true;
        }
        catch { windHook?.Dispose(); jobHook?.Dispose(); poseHook?.Dispose(); finalizeHook?.Dispose(); constraintHook?.Dispose(); loadHook?.Dispose(); unloadHook?.Dispose(); throw; }
    }

    public void Configure(Settings value, bool forceRebuild = false)
    {
        var next = value.Snapshot();
        var rebuild = forceRebuild || failed || !Volatile.Read(ref settings).SameNativeConfiguration(next);
        failed = false;
        idleFailed = false;
        Volatile.Write(ref settings, next);
        if (rebuild) Interlocked.Increment(ref generation);
    }

    private void OnFramework(IFramework _)
    {
        if (slots?.HasRetired == true) slots.CollectRetired();
        var cfg = Volatile.Read(ref settings);
        var pose = client.IsGPosing;
        IGameObject? actor = objects.LocalPlayer;
        // Slot 201 is the photo-mode copy of the player. Only accept a matching identity.
        if (actor != null && pose && !cfg.PauseInGPose)
        {
            var copy = objects[201];
            actor = copy is ICharacter && string.Equals(copy.Name.TextValue, actor.Name.TextValue, StringComparison.Ordinal) ? copy : null;
        }
        var driveCopy = pose && !cfg.PauseInGPose;
        if (usingPoseCopy != driveCopy)
        {
            Volatile.Write(ref localDraw, 0);
            try { Restore(); }
            catch (Exception ex)
            {
                failed = true;
                Status = "角色切换时恢复物理失败，请重绘自身";
                log.Error(ex, "Could not restore the previous physics owner on GPose transition");
            }
            usingPoseCopy = driveCopy;
            Interlocked.Increment(ref generation);
        }
        if (pose != inPose) { inPose = pose; Interlocked.Increment(ref generation); }
        var draw = actor == null ? 0 : (nint)((NativeActor*)actor.Address)->DrawObject;
        if (draw != Volatile.Read(ref localDraw)) { Interlocked.Increment(ref generation); idleMotion.Reset(); }
        Volatile.Write(ref localDraw, draw);
        if (!failed && Rebuilds == 0)
            Status = draw == 0 ? "等待可用的自身角色" : "已找到自身，等待物理入口回调";

        var game = GameFramework.Instance();
        Volatile.Write(ref bgModule, game == null ? 0 : (nint)game->BGCollisionModule);
        var active = !disposed && !failed && cfg.Enabled && cfg.CharacterCollision && cfg.TailStrength > 0
            && !(pose && cfg.PauseInGPose) && !conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51];
        characters.Update(actor, draw, active, client.TerritoryType, pose, Now);
        var binding = Volatile.Read(ref idleBindings);
        var tailIdle = cfg.TailStrength > 0 && binding.Tail != 0;
        var earsIdle = cfg.Ears && (binding.LeftEar != 0 || binding.RightEar != 0);
        var allowed = !disposed && !failed && !idleFailed && cfg.Enabled && cfg.RandomIdleMotions
            && (tailIdle || earsIdle) && actor != null && draw != 0 && !(cfg.PauseInGPose && pose)
            && !conditions[ConditionFlag.InCombat] && !conditions[ConditionFlag.Mounted]
            && !conditions[ConditionFlag.Casting] && !conditions[ConditionFlag.Unconscious]
            && !conditions[ConditionFlag.BetweenAreas] && !conditions[ConditionFlag.BetweenAreas51]
            && !conditions[ConditionFlag.WatchingCutscene] && !conditions[ConditionFlag.OccupiedInCutSceneEvent];
        var frame = idleMotion.Update(Now, actor?.Position ?? default, actor?.Rotation ?? 0,
            allowed, tailIdle, earsIdle, cfg.TailType);
        if (cfg.RandomIdleMotions && cfg.Enabled && !tailIdle && !earsIdle)
            frame = frame with { Status = "等待已启用且受支持的耳尾骨链" };
        Volatile.Write(ref idleFrame, cfg.RandomIdleMotions ? frame : IdleMotionFrame.Empty);
    }

    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void OnCreateJobs(nint module, nint updater)
    {
        Interlocked.Increment(ref jobCallbacks);
        ApplyAtBoundary(module, false);
        jobHook!.Original(module, updater);
    }

    private void OnWind(nint controller, nint actor, nint draw, float delta, byte flags)
    {
        Interlocked.Increment(ref windCallbacks);
        var module = RuntimeBinding.ModuleForDraw(draw, Volatile.Read(ref localDraw));
        if (module != 0) ApplyAtBoundary(module, true);
        // Always let the game calculate its current direction, gusts and per-group variation.
        windHook!.Original(controller, actor, draw, delta, flags);
        try
        {
            if (module != 0 && slots != null && !slots.IsChanging)
            {
                lock (slots.Gate)
                    if (!disposed && !failed && !slots.IsChanging && module == currentModule) BindTail(module);
            }
        }
        catch (Exception ex) { StopContacts(ex); }
    }

    private void ApplyAtBoundary(nint module, bool windBoundary)
    {
        if (slots == null || slots.IsChanging || !RuntimeBinding.OwnsModule(module, Volatile.Read(ref localDraw), out _)) return;
        lock (slots.Gate)
        {
            if (disposed || failed || slots.IsChanging) return;
            try
            {
                var draw = Volatile.Read(ref localDraw);
                // The callback's module is live; do not dereference a cached draw pointer after a redraw.
                if (RuntimeBinding.OwnsModule(module, draw, out var skeleton))
                {
                    if (windBoundary) Interlocked.Increment(ref localWindCallbacks);
                    else Interlocked.Increment(ref localJobCallbacks);
                    var handle = *(nint*)(module + 0x190);
                    var vector = *(nint*)(module + 0xA0);
                    var first = vector == 0 || *(nint*)(module + 0xA8) <= vector ? 0 : *(nint*)vector;
                    var revision = Volatile.Read(ref generation);
                    if (handle != 0 && (module != currentModule || skeleton != currentSkeleton || handle != currentHandle
                        || vector != currentVector || first != currentFirstSimulator || revision != appliedGeneration))
                    {
                        var cfg = Volatile.Read(ref settings).Snapshot();
                        if (cfg.PauseInGPose && inPose) cfg.Enabled = false;
                        Replace(module, skeleton, handle, cfg);
                        appliedGeneration = revision;
                    }
                    if (handle == 0) Status = "已找到自身物理模块，等待资源加载";
                    else BindTail(module);
                }
            }
            catch (Exception ex)
            {
                failed = true;
                Status = "接管暂停：" + ex.Message;
                Volatile.Write(ref contactChain, 0);
                log.Error(ex, "EarTailPhysics stopped after a descriptor validation failure");
                try { Restore(); } catch (Exception restoreError) { log.Error(restoreError, "Automatic restore failed; redraw the local character"); }
                Status = "接管暂停：" + ex.Message;
            }
        }
    }

    private bool BoneExists(nint skeleton, string bone)
    {
        byte* name = stackalloc byte[32];
        NativeMemoryView.SetName(name, bone);
        return findBone!(skeleton, name) != ushort.MaxValue;
    }

    private void Replace(nint module, nint skeleton, nint handle, Settings cfg)
    {
        if (*(uint*)(handle + 0xAC) == 0) throw new InvalidDataException("Unreferenced physics resource");
        var windState = NativeWindState.Capture(module);
        var owner = slots!;
        var source = owner.SourceFor(module, handle);
        var previousTail = view?.TailSimulatorIndex ?? -1;
        ClearBindings();
        DescriptorBuilder? next = null;
        if (cfg.Enabled)
        {
            next = new DescriptorBuilder((byte*)source, cfg, BoneExists(skeleton, "j_mimi_l") && BoneExists(skeleton, "j_mimi_r"));
            owner.Install(module, source, next);
        }
        else owner.Restore(module);

        view = next;
        currentModule = module; currentSkeleton = skeleton; currentHandle = *(nint*)(module + 0x190);
        currentVector = *(nint*)(module + 0xA0);
        currentFirstSimulator = currentVector == 0 || *(nint*)(module + 0xA8) <= currentVector ? 0 : *(nint*)currentVector;
        windState.Restore(module, next?.HasTail == true ? next.TailSimulatorIndex : previousTail);
        Rebuilds++;
        contactsFailed = false;
        BindTail(module);
        var ears = next?.HasEars == true;
        var tail = next?.HasTail == true;
        Status = !cfg.Enabled ? "已恢复加载来源的原始物理" : $"已接管：耳朵 {(ears ? "✓" : "未启用／骨链不支持")} · 尾巴 {(tail ? "✓" : "原版／骨链不支持")}";
        var sourceGroups = *(byte*)(source + 0xD0);
        var slotGroups = *(byte*)(currentHandle + 0xD0);
        var runtimeGroups = NativeWindState.Count(module, out _);
        GroupStatus = $"基础物理组：来源 {sourceGroups} · 当前描述 {slotGroups} · 运行 {runtimeGroups}";
        log.Information("EarTailPhysics rebuilt local physics: ears={Ears}, tail={Tail}, ground={Ground}, scene={Scene}, sourceGroups={Source}, slotGroups={Slot}, runtimeGroups={Runtime}",
            ears, tail, cfg.GroundCollision, cfg.SceneCollision, sourceGroups, slotGroups, runtimeGroups);
    }

    private void ClearBindings()
    {
        Volatile.Write(ref idleBindings, IdleMotionBindings.Empty);
        Volatile.Write(ref contactChain, 0);
        Volatile.Write(ref preview, null);
        contactState = null;
    }

    private void OnDetached(nint module)
    {
        if (module != currentModule) return;
        GroupStatus = "基础物理组等待读取";
        ClearBindings();
        view = null;
        currentModule = currentSkeleton = currentHandle = currentVector = currentFirstSimulator = 0;
    }

    private void BindTail(nint module)
    {
        BindIdleChains(module);
        if (contactsFailed) return;
        var tail = RuntimeBinding.TailChain(module, view?.TailSimulatorIndex ?? -1, view?.TailChainIndex ?? -1, out var sim);
        if (tail == 0)
        {
            Volatile.Write(ref contactChain, 0);
            Volatile.Write(ref preview, null);
            contactState = null; TailWind = 0; TailSimulating = false;
            TailStatus = view?.HasTail == true ? "尾链尚未就绪" : "尾巴为原版／未启用或骨链不支持";
            return;
        }
        if (tail != Volatile.Read(ref contactChain) || contactState == null)
        {
            contactState = new SceneContacts.State(module);
            Volatile.Write(ref contactChain, tail);
        }
        var wind = *(Vector3*)(sim + 0x40);
        TailWind = ContactMath.Finite(wind) ? wind.Length() : 0;
        TailSimulating = *(byte*)(sim + 0x444) != 0;
        TailStatus = TailSimulating ? "尾链已绑定，原生模拟已启用" : "尾链已绑定，当前动作暂停原生模拟";
    }

    private void BindIdleChains(nint module)
    {
        if (idleFailed || !Volatile.Read(ref settings).RandomIdleMotions || view == null)
        { Volatile.Write(ref idleBindings, IdleMotionBindings.Empty); return; }
        var tail = RuntimeBinding.Chain(module, view.TailSimulatorIndex, view.TailChainIndex, 5, out _);
        var left = RuntimeBinding.Chain(module, view.LeftEarSimulatorIndex, view.LeftEarChainIndex, 2, out _);
        var right = RuntimeBinding.Chain(module, view.RightEarSimulatorIndex, view.RightEarChainIndex, 2, out _);
        var old = Volatile.Read(ref idleBindings);
        if (old.Module != module || old.Tail != tail || old.LeftEar != left || old.RightEar != right)
            Volatile.Write(ref idleBindings, new(module, tail, left, right));
    }

    private void OnConstraints(nint chain, nint context, byte flags)
    {
        Span<IdleMotionTargets.SavedTarget> saved = stackalloc IdleMotionTargets.SavedTarget[5];
        byte* particles = null;
        byte* drivenNodes = null;
        var count = 0;
        try
        {
            var cfg = Volatile.Read(ref settings);
            var frame = Volatile.Read(ref idleFrame);
            if (!disposed && !failed && !idleFailed && cfg.Enabled && cfg.RandomIdleMotions && frame.HasMotion
                && Now - frame.Time is >= 0 and < .5)
            {
                var part = RuntimeBinding.IdleChainPart(chain, Volatile.Read(ref localDraw), Volatile.Read(ref idleBindings));
                if ((part == IdlePart.Tail && cfg.TailStrength == 0) || ((part is IdlePart.LeftEar or IdlePart.RightEar) && !cfg.Ears))
                    part = IdlePart.None;
                particles = IdleMotionTargets.Apply((byte*)chain, part, frame, saved, out drivenNodes, out count);
                if (particles != null) Interlocked.Increment(ref idleTargetUpdates);
            }
        }
        catch (Exception ex)
        {
            idleFailed = true;
            Volatile.Write(ref idleBindings, IdleMotionBindings.Empty);
            log.Error(ex, "Random idle targets disabled after validation failure");
        }
        try
        {
            // Native attraction/length constraints run before body, scene and pose processing.
            constraintHook!.Original(chain, context, flags);
        }
        finally
        {
            // The audited function does not replace particle storage or write target +0x40.
            // Restore targets and temporary tail attraction even on a delegate exception.
            IdleMotionTargets.Restore(particles, drivenNodes, saved, count);
        }
    }

    private SceneContacts.State? OwnedContactState(nint chain)
    {
        if (disposed || failed || chain != Volatile.Read(ref contactChain) || contactState is not { } state) return null;
        // Validate ownership from the LIVE callback object, never a stale cached draw pointer.
        var skeleton = *(nint*)(chain + 0x10);
        var owner = skeleton == 0 ? 0 : *(nint*)(skeleton + 0xB8);
        return owner != 0 && owner == Volatile.Read(ref localDraw) && *(nint*)(owner + 0x158) == state.Module ? state : null;
    }

    private void StopContacts(Exception ex)
    {
        contactsFailed = true;
        Volatile.Write(ref contactChain, 0);
        Volatile.Write(ref preview, null);
        Status = "场景碰撞暂停：" + ex.Message;
        log.Error(ex, "EarTailPhysics scene contact disabled after error");
    }

    private void OnPose(nint chain, nint context)
    {
        try
        {
            if (OwnedContactState(chain) is { } state)
            {
                Interlocked.Increment(ref tailPoseCallbacks);
                // Keep one immutable profile across all substeps and the corresponding preview.
                var cfg = state.FrameSettings ??= Volatile.Read(ref settings);
                if (cfg.Enabled && cfg.TailStrength > 0)
                    contacts!.Resolve((byte*)chain, state, cfg, Volatile.Read(ref bgModule),
                        characters.Frame.For(Volatile.Read(ref localDraw), Now));
            }
        }
        catch (Exception ex) { StopContacts(ex); }
        // Native pose construction consumes corrected particles, including an opted-in root.
        // Correcting particles only in OnFinalize is too late for the native node matrices.
        poseHook!.Original(chain, context);
    }

    private void OnFinalize(nint chain, byte fixedLength, float blend)
    {
        SceneContacts.State? state = null;
        try { state = OwnedContactState(chain); }
        catch (Exception ex) { StopContacts(ex); }
        // Contact projection already bounded the lengths. Preserve corrected translations;
        // native pose construction and finalization continue to own bone rotations/blending.
        finalizeHook!.Original(chain, state?.ContactAdjusted == true ? (byte)0 : fixedLength, blend);
        if (state == null) return;
        try
        {
            var cfg = state.FrameSettings ?? Volatile.Read(ref settings);
            Volatile.Write(ref preview, Volatile.Read(ref previewVisible) && cfg.ShowCollisionPreview
                ? SceneContacts.CapturePreview((byte*)chain, state, cfg, Volatile.Read(ref bgModule) != 0) : null);
        }
        catch (Exception ex) { StopContacts(ex); }
        finally { state.ContactAdjusted = false; state.ContactMask = 0; state.FrameSettings = null; }
    }

    private void Restore()
    {
        ClearBindings();
        Volatile.Write(ref idleFrame, IdleMotionFrame.Empty);
        slots?.RestoreAll();
    }

    public void Dispose()
    {
        if (disposed) return;
        if (slots != null) { lock (slots.Gate) disposed = true; }
        else disposed = true;
        if (Supported)
        {
            framework.Update -= OnFramework;
            try
            {
                if (framework.IsInFrameworkUpdateThread) Restore();
                else framework.RunOnFrameworkThread(Restore).GetAwaiter().GetResult();
            }
            catch (Exception ex) { log.Error(ex, "Restore failed; redraw the local character to restore original physics"); }
        }
        windHook?.Disable(); jobHook?.Disable(); poseHook?.Disable(); finalizeHook?.Disable(); constraintHook?.Disable();
        windHook?.Dispose(); jobHook?.Dispose(); poseHook?.Dispose(); finalizeHook?.Dispose(); constraintHook?.Dispose();
        loadHook?.Dispose(); unloadHook?.Dispose();
        if (slots?.HasRetired == true)
            log.Warning("A native consumer still holds a retired physics descriptor at shutdown; its backing storage remains pinned");
    }
}
