using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using DrawObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace EarTailPhysics;

internal sealed unsafe class CharacterSampler(IObjectTable objects)
{
    internal readonly CharacterProxies Proxies = new();
    private readonly List<(float Distance, BodyCapsule Body)> candidates = [];
    private readonly HashSet<nint> seen = [];
    private CharacterFrame frame = CharacterFrame.Empty;
    private uint territory;
    private bool photoMode;
    private nint owner;
    private bool collecting;
    internal CharacterFrame Frame => Volatile.Read(ref frame);

    internal void Update(IGameObject? local, nint draw, bool enabled, uint zone, bool pose, double now)
    {
        if (owner != draw || territory != zone || photoMode != pose || collecting != enabled)
        {
            Volatile.Write(ref frame, CharacterFrame.Empty);
            Proxies.Clear();
            owner = draw; territory = zone; photoMode = pose; collecting = enabled;
        }
        if (!enabled || local == null || draw == 0 || zone == 0 || now - Frame.Time < 1d / 30) return;
        var origin = (Vector3)((DrawObject*)draw)->Object.Position;
        if (!ContactMath.Finite(origin)) { Volatile.Write(ref frame, CharacterFrame.Empty); return; }
        candidates.Clear(); seen.Clear(); seen.Add(draw);
        foreach (var actor in objects)
        {
            var index = actor.ObjectIndex;
            if (!BodyCapsule.OtherWorldSlot(index, pose)
                || actor.Address == local.Address || actor.ObjectKind is not (ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Retainer)) continue;
            var native = (GameObject*)actor.Address;
            var model = native->DrawObject;
            if (model == null || !model->IsVisible || !seen.Add((nint)model)) continue;
            var feet = (Vector3)model->Object.Position;
            var source = index is >= 200 and < 440 ? CharacterSource.ClientActor
                : actor.ObjectKind == ObjectKind.Pc ? CharacterSource.Player : CharacterSource.Npc;
            if (!BodyCapsule.TryStanding(feet, native->Height, actor.HitboxRadius, source, out var body)) continue;
            var distance = body.Clearance(origin);
            if (distance <= 6) candidates.Add((distance, body));
        }
        Proxies.Gather(now, origin, candidates);
        candidates.Sort(static (l, r) => l.Distance.CompareTo(r.Distance));
        var count = Math.Min(candidates.Count, 32);
        var bodies = count > 0 ? new BodyCapsule[count] : Array.Empty<BodyCapsule>();
        for (var i = 0; i < count; i++) bodies[i] = candidates[i].Body;
        Volatile.Write(ref frame, new(draw, now, bodies));
    }
}
