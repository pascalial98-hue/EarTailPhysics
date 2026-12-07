using System.Numerics;
using EarTailPhysics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Native = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Model = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;

// Stand-ins for framework-thread discovery. The production build compiles against the CN SDK.
namespace Dalamud.Game.ClientState.Objects.Enums { internal enum ObjectKind { Pc, BattleNpc, EventNpc, Retainer, EventObj } }
namespace Dalamud.Game.ClientState.Objects.Types
{
    internal interface IGameObject { ushort ObjectIndex { get; } nint Address { get; } ObjectKind ObjectKind { get; } float HitboxRadius { get; } }
}
namespace Dalamud.Plugin.Services { internal interface IObjectTable : IEnumerable<IGameObject> {} }
namespace FFXIVClientStructs.FFXIV.Client.Graphics.Scene
{
    internal struct SceneObject { internal Vector3 Position; }
    internal struct DrawObject { internal SceneObject Object; internal bool IsVisible; }
}
namespace FFXIVClientStructs.FFXIV.Client.Game.Object
{
    internal unsafe struct GameObject { internal Model* DrawObject; internal float Height; }
}

unsafe partial class Program
{
    private sealed record Actor(ushort ObjectIndex, nint Address, ObjectKind ObjectKind, float HitboxRadius) : IGameObject;
    private sealed class Table : List<IGameObject>, Dalamud.Plugin.Services.IObjectTable { }

    static void TestActorDiscovery()
    {
        using var mem = new NativeMemoryView();
        var table = new Table();
        var origin = new Vector3(22, 5, 19);
        Actor Add(ushort index, ObjectKind kind, Vector3 position, bool visible = true)
        {
            var model = (Model*)mem.Allocate(sizeof(Model));
            model->Object.Position = position; model->IsVisible = visible;
            var obj = (Native*)mem.Allocate(sizeof(Native));
            obj->DrawObject = model; obj->Height = 1.8f;
            var actor = new Actor(index, (nint)obj, kind, .35f);
            table.Add(actor); return actor;
        }
        var me = Add(0, ObjectKind.Pc, origin);
        var player = Add(8, ObjectKind.Pc, origin + Vector3.UnitX);
        var npc = Add(490, ObjectKind.EventNpc, origin + Vector3.UnitZ);
        var partner = Add(201, ObjectKind.Pc, origin - Vector3.UnitX);
        Add(440, ObjectKind.Pc, origin);
        Add(4, ObjectKind.Pc, origin, false);
        Add(10, ObjectKind.EventObj, origin);
        Add(12, ObjectKind.BattleNpc, origin + new Vector3(40, 0, 0));
        table.Add(new Actor(14, player.Address, ObjectKind.Pc, .5f));
        var sampler = new CharacterSampler(table);
        var draw = (nint)((Native*)me.Address)->DrawObject;
        sampler.Update(me, draw, true, 1, false, 1);
        var bodies = sampler.Frame.Bodies;
        Assert(bodies.Length == 3 && bodies.Select(b => b.Source).Distinct().Count() == 3, "Detect one other player, one NPC, one client actor while excluding previews, self, shared draws, hidden and remote objects");
        Assert(bodies.Any(b => b.A.X == origin.X - 1), "Client actor sampled from its model transform");
        table.Remove(partner); table.Remove(npc);
        sampler.Update(me, draw, true, 1, false, 1.10);
        Assert(sampler.Frame.Bodies.Length == 1, "Despawned characters dropped on next sample");
        sampler.Proxies.Update("producer.actor", origin, origin + Vector3.UnitX, .2f, 1.1);
        sampler.Update(me, draw, true, 1, false, 1.15);
        Assert(sampler.Frame.Bodies.Any(x => x.Source == CharacterSource.Proxy), "IPC actor participates in normal discovery");
        sampler.Update(me, draw, true, 2, false, 1.16);
        Assert(sampler.Frame.Bodies.Length == 1, "Zone switch forgets old proxies immediately");
        sampler.Update(me, draw, false, 2, false, 1.17);
        Assert(sampler.Frame.Bodies.Length == 0, "Switch off clears frame before next physics update");
        table.Clear(); table.Add(me); table.Add(partner);
        var copyDraw = (nint)((Native*)partner.Address)->DrawObject;
        var second = Add(202, ObjectKind.Pc, origin);
        sampler.Update(partner, copyDraw, true, 2, true, 2);
        Assert(sampler.Frame.For(copyDraw, 2).Length == 1 && sampler.Frame.For(draw, 2).Length == 0, "In GPose skip both copies of self but include a separate local actor");
        ((Native*)second.Address)->DrawObject = null;
        sampler.Update(partner, copyDraw, true, 2, true, 2.1);
        Assert(sampler.Frame.Bodies.Length == 0, "Redrawing actor with no model immediately disappears");
    }
}
