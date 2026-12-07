using System.Numerics;

namespace EarTailPhysics;

internal enum CharacterSource { Player, Npc, ClientActor, Proxy }

internal readonly record struct BodyCapsule(Vector3 A, Vector3 B, float Radius, CharacterSource Source)
{
    internal static bool TryStanding(Vector3 feet, float height, float hitbox, CharacterSource source, out BodyCapsule body)
    {
        body = default;
        if (!ContactMath.Finite(feet)) return false;
        if (!float.IsFinite(height) || height < .15f) height = 1.65f;
        height = Math.Min(height, 20);
        // Combat reach is generally wider than the visible torso. Limit it by model height.
        var radius = float.IsFinite(hitbox) && hitbox > 0 ? hitbox * .58f : height * .16f;
        radius = Math.Clamp(radius, Math.Min(.08f, height * .25f), Math.Min(3, height * .34f));
        body = new(feet + Vector3.UnitY * radius, feet + Vector3.UnitY * (height - radius), radius, source);
        return true;
    }

    internal static bool OtherWorldSlot(int index, bool pose) =>
        index > 0 && index is not (>= 440 and < 448) && !(pose && index == 201);

    public bool Valid => ContactMath.Finite(A) && ContactMath.Finite(B) && Radius is >= .02f and <= 3
        && Vector3.DistanceSquared(A, B) <= 400;

    private Vector3 Closest(Vector3 p)
    {
        var axis = B - A;
        var len = axis.LengthSquared();
        return len < 1e-8f ? A : A + axis * Math.Clamp(Vector3.Dot(p - A, axis) / len, 0, 1);
    }

    public float Clearance(Vector3 p) => Vector3.Distance(p, Closest(p)) - Radius;

    internal static bool ProjectNearest(ReadOnlySpan<BodyCapsule> bodies, ref Vector3 point,
        Vector3 previous, float nodeRadius, out Vector3 normal)
    {
        // One correction per node and iteration, even when many actors overlap in a crowd.
        normal = default;
        var nearest = -1;
        var clearance = nodeRadius;
        for (var i = 0; i < bodies.Length; i++)
        {
            var d = bodies[i].Clearance(point);
            if (d < clearance) { nearest = i; clearance = d; }
        }
        return nearest >= 0 && bodies[nearest].Project(ref point, previous, nodeRadius, out normal);
    }

    public bool Project(ref Vector3 p, Vector3 previous, float nodeRadius, out Vector3 normal)
    {
        normal = default;
        var center = Closest(p);
        var delta = p - center;
        var distance = delta.Length();
        var depth = Radius + nodeRadius - distance;
        if (!(depth > .00001f)) return false;
        if (distance > .00001f) normal = delta / distance;
        else
        {
            var side = previous - Closest(previous);
            if (side.LengthSquared() < 1e-8f)
            {
                var axis = B - A;
                side = axis.LengthSquared() < 1e-8f ? Vector3.UnitX
                    : Vector3.Cross(axis, MathF.Abs(Vector3.Normalize(axis).X) < .8f ? Vector3.UnitX : Vector3.UnitZ);
            }
            normal = Vector3.Normalize(side);
        }
        // A large mob spawning on top of a tail must not teleport a node several metres.
        p += normal * Math.Min(depth, .06f);
        return true;
    }
}

internal sealed record CharacterFrame(nint Owner, double Time, BodyCapsule[] Bodies)
{
    internal static readonly CharacterFrame Empty = new(0, 0, []);
    internal ReadOnlySpan<BodyCapsule> For(nint owner, double now) =>
        Owner != 0 && Owner == owner && now - Time is >= 0 and <= .20 ? Bodies : [];
}

internal sealed class CharacterProxies
{
    private readonly Dictionary<string, (BodyCapsule Body, double Time)> entries = new(StringComparer.Ordinal);
    private readonly List<string> expired = [];

    internal bool Update(string key, Vector3 a, Vector3 b, float radius, double now)
    {
        var body = new BodyCapsule(a, b, radius, CharacterSource.Proxy);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || !body.Valid) return false;
        lock (entries)
        {
            if (entries.Count >= 128 && !entries.ContainsKey(key)) return false;
            entries[key] = (body, now);
            return true;
        }
    }

    internal void Gather(double now, Vector3 origin, List<(float Distance, BodyCapsule Body)> output)
    {
        lock (entries)
        {
            foreach (var (key, item) in entries)
            {
                if (now - item.Time is < 0 or > .35) { expired.Add(key); continue; }
                var d = item.Body.Clearance(origin);
                if (d <= 6) output.Add((d, item.Body));
            }
            foreach (var key in expired) entries.Remove(key);
            expired.Clear();
        }
    }

    internal void Clear() { lock (entries) entries.Clear(); }
}
