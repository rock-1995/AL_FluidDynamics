using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static partial class StrandRuntime
{
    // The pooling radius intentionally bridges a small gap. Washing is local:
    // only a physical water sweep can pick a drop up, not an entire connected
    // trail. Sample the live pose so moving the wearer does not paint a sweep.
    private readonly record struct WashEntry(StrandPoint Point, N3 Position, int Next);
    private static readonly Dictionary<(int, int, int), int> washCells = new();
    private static readonly List<WashEntry> washEntries = new();
    private static float washRadius, washLife, washSpeed;

    private static int WashCell(float x) => (int)MathF.Floor(x / .03f);

    internal static void ClearWash()
    {
        washCells.Clear();
        washEntries.Clear();
        washRadius = 0;
    }

    internal static void PrepareWash(PersonState target, float speed, float life, bool spraying)
    {
        ClearWash();
        if (!StrandConfig.UseStrands.Value) return;
        BindFaces(UnityEngine.Time.timeAsDouble, target);
        if (!spraying) return;
        washSpeed = speed;
        washLife = life;
        var face = target.Human.Face?.rendFace;
        foreach (var s in shots)
        {
            if (!s.InGun) continue;
            foreach (var p in s.Solver.Points)
            {
                if (p.Rinsed || p.Volume <= 0 || p.RootPinned) continue;
                var at = p.Position;
                if (p.Pinned)
                {
                    if (!s.Contacts.TryGetValue(p, out var c) || c.Person != target ||
                        !c.ResolveFace(face, out var changed) ||
                        !c.Face.Read(out var pos)) continue;
                    if (changed) s.Reposition = true;
                    at = Numerics(pos) / UnitsPerMetre + c.Offset;
                }
                else if (!p.Visible || p.Gap || p.Placing) continue;
                var key = (WashCell(at.X), WashCell(at.Y), WashCell(at.Z));
                int next = washCells.GetValueOrDefault(key, -1);
                washCells[key] = washEntries.Count;
                washEntries.Add(new WashEntry(p, at, next));
                washRadius = Math.Max(washRadius, p.Radius);
            }
        }
    }

    internal static void WashSweep(N3 start, N3 end, float radius)
    {
        if (washEntries.Count == 0) return;
        var d = end - start;
        float squared = d.LengthSquared();
        var extent = new N3(radius + washRadius);
        var lo = N3.Min(start, end) - extent;
        var hi = N3.Max(start, end) + extent;
        int x0 = WashCell(lo.X), y0 = WashCell(lo.Y), z0 = WashCell(lo.Z);
        int x1 = WashCell(hi.X), y1 = WashCell(hi.Y), z1 = WashCell(hi.Z);
        // A long diagonal or very few deposits cost less to test directly.
        if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) >= washEntries.Count)
        {
            for (int i = 0; i < washEntries.Count; i++) Test(washEntries[i]);
            return;
        }
        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            if (!washCells.TryGetValue((x, y, z), out int i)) continue;
            for (; i >= 0; i = washEntries[i].Next) Test(washEntries[i]);
        }

        void Test(WashEntry e)
        {
            var p = e.Point;
            if (p.Rinsed) return;
            float t = squared > 0 ? Math.Clamp(N3.Dot(e.Position - start, d) / squared, 0, 1) : 0;
            float reach = radius + p.Radius;
            if (N3.DistanceSquared(e.Position, start + t * d) > reach * reach) return;
            p.WashDuration = p.WashLeft = washLife;
            p.WashSpeed = washSpeed;
            p.ClearTrail();
        }
    }
}
