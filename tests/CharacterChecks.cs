using System.Numerics;
using System.Runtime.InteropServices;
using EarTailPhysics;

unsafe partial class Program
{
    static void TestCharacterContacts()
    {
        var build = ClientBuild.FromHash("15a24e8e26491b0cd0cb210897b8cc3540b786cf9d982e4102f6681fefdb3fb4");
        Assert(build != null && ClientBuild.FromHash("unsupported") == null, "New build recognized, unknown build stays inactive");
        Assert(!BodyCapsule.OtherWorldSlot(0, false) && !BodyCapsule.OtherWorldSlot(201, true)
            && !BodyCapsule.OtherWorldSlot(440, false) && !BodyCapsule.OtherWorldSlot(447, true), "Exclude self, GPose self and UI preview actors");
        Assert(BodyCapsule.OtherWorldSlot(201, false) && BodyCapsule.OtherWorldSlot(300, true)
            && BodyCapsule.OtherWorldSlot(490, false), "Keep independent client actors and NPCs");
        var feet = new Vector3(.7f, -.5f, .12f);
        foreach (var source in Enum.GetValues<CharacterSource>())
        {
            Assert(BodyCapsule.TryStanding(feet, 1.8f, .32f, source, out var body) && body.Valid && body.Source == source, "Candidate accepts each role");
            Assert(body.Clearance(feet + Vector3.UnitY * .8f) < 0 && body.Clearance(feet + Vector3.UnitY * 2) > 0, "Finite vertical body bounds");
        }
        Assert(!BodyCapsule.TryStanding(new(float.NaN, 0, 0), 1, 1, CharacterSource.Player, out _), "Reject damaged draw position");
        Assert(BodyCapsule.TryStanding(feet, float.NaN, float.PositiveInfinity, CharacterSource.Npc, out var fallback) && fallback.Valid, "Invalid model dimensions get finite fallback");
        var sphere = new BodyCapsule(Vector3.Zero, Vector3.Zero, .1f, CharacterSource.Proxy);
        var center = Vector3.Zero;
        Assert(sphere.Project(ref center, Vector3.Zero, .1f, out var normal) && normal == Vector3.UnitX && center.Length() < .1f, "Degenerate capsule and centerline have a bounded response");
        var crowded = Vector3.Zero;
        Assert(BodyCapsule.ProjectNearest(Enumerable.Repeat(sphere, 32).ToArray(), ref crowded, Vector3.Zero, .1f, out _)
            && crowded == center, "Stacked crowd does not multiply the per-step response");
        var frame = new CharacterFrame(3, 10, [sphere]);
        Assert(frame.For(3, 10.1).Length == 1 && frame.For(4, 10.1).IsEmpty && frame.For(3, 10.3).IsEmpty && frame.For(3, 9).IsEmpty, "Reject stale snapshots and other draw owners");
        var proxies = new CharacterProxies();
        var output = new List<(float, BodyCapsule)>();
        Assert(!proxies.Update("", feet, feet, .2f, 1) && !proxies.Update("x", feet, feet, float.NaN, 1), "Reject invalid IPC shapes");
        Assert(proxies.Update("example.actor", feet, feet + Vector3.UnitX, .2f, 1), "Accept horizontal proxy");
        proxies.Gather(1.1, feet + new Vector3(25), output);
        Assert(output.Count == 0, "Discard distant proxy");
        proxies.Gather(1.2, feet, output);
        Assert(output.Count == 1 && output[0].Item2.Source == CharacterSource.Proxy, "Live virtual actor included");
        output.Clear(); proxies.Gather(1.4, feet, output);
        Assert(output.Count == 0, "Vanished virtual actor expires");

        using var mem = new NativeMemoryView();
        var module = mem.Allocate(0x590);
        var chain = mem.Allocate(0x180);
        var particles = mem.Allocate(5 * 96);
        *(Matrix4x4*)(module + 0x10) = Matrix4x4.Identity;
        *(ushort*)(chain + 0xE8) = 5;
        *(byte**)(chain + 0x20) = particles;
        SceneContacts.RayDelegate ray = (nint _, SceneContacts.Hit* h, Vector3* a, Vector3* b, float d, int l, int* f) => throw new Exception("Unexpected floor query");
        SceneContacts.SweepDelegate sweep = (nint _, SceneContacts.Hit* h, Vector4* a, Vector3* b, float d, int l, int* f) => throw new Exception("Unexpected scene query");
        var solver = new SceneContacts(Marshal.GetFunctionPointerForDelegate(ray), Marshal.GetFunctionPointerForDelegate(sweep));
        var cfg = new Settings { CharacterCollision = true, ContactNodeRadii = [.05f,.05f,.05f,.05f,.05f] }.Snapshot();
        var off = new Settings().Snapshot();
        Assert(!cfg.SameNativeConfiguration(off), "Character-only detection requests a continuously simulated tail");
        foreach (var source in Enum.GetValues<CharacterSource>())
        {
            for (int i = 0; i < 5; i++)
            {
                var p = new Vector3(.2f * i, 0, 0);
                *(Vector3*)(particles + i * 96) = *(Vector3*)(particles + i * 96 + 0x40) = p;
                *(Vector3*)(particles + i * 96 + 0x20) = Vector3.UnitZ * .1f;
            }
            var state = new SceneContacts.State((nint)module);
            BodyCapsule.TryStanding(feet, 1.8f, .32f, source, out var body);
            BodyCapsule.TryStanding(feet + Vector3.UnitZ * 3, 1.8f, .32f, source, out var far);
            Assert(!solver.Resolve(chain, state, cfg, 0, [far]) && !solver.Resolve(chain, state, off, 0, [body]), "No contact at a distance or when disabled");
            var before = solver.CharacterCorrections;
            Assert(solver.Resolve(chain, state, cfg, 0, [body]), "Approaching body moves tail without scene module");
            Assert(solver.CharacterCorrections == before + 1 && solver.Queries == 0 && (state.ContactMask & 3) == 0, "Count character response once and protect root");
            NearVector(*(Vector3*)particles, Vector3.Zero, "Protected attachment stays fixed");
            NearVector(*(Vector3*)(particles + 96), new(.2f, 0, 0), "Protected proximal anchor stays fixed");
            Assert((*(Vector3*)(particles + 3 * 96)).Z < -.015f, "Middle-tail section yields away from the body");
            Assert(!solver.Resolve(chain, state, cfg, 0, []) && !state.Initialized, "Despawn clears temporal contact");
        }
        GC.KeepAlive(ray); GC.KeepAlive(sweep);
    }
}
