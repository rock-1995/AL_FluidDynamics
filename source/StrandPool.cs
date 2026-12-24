using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Decide the state of all attached drops in the same settled pose. The
// volume test starts a pool. Flowing drops stay together while touching.
internal sealed class StrandPool
{
    internal const float ShotSpeed = .008733625f, LeakSpeed = .02183406f;
    // Spatial index only. The physical radii determine which cells to visit.
    private const float CellWidth = .03f;
    internal enum Phase { Ordinary, Flowing, Bead }
    internal class Member
    {
        internal Phase Pool;
        internal float SpeedScale;
        internal bool Slid, HasNeighbor;
        internal N3 SlideDelta;
        internal long LastGroup;
        internal long RecentTail;
        private double idleSeconds;

        internal bool ExpiredIdle(List<StrandPoint> points, int index, float dt, float limit)
        {
            var p = points[index];
            if (limit <= 0)
            {
                idleSeconds = 0;
                return false;
            }
            if (!p.Visible || p.Placing || p.Placed) return false;
            // A temporary gap in a strand does not sever either link.
            if (!p.Pinned || p.RootPinned || p.Volume <= 0 || Slid || HasNeighbor ||
                (index > 0 && !p.BreakBefore) ||
                (index + 1 < points.Count && !points[index + 1].BreakBefore))
            {
                idleSeconds = 0;
                return false;
            }
            if (dt > 0) idleSeconds += dt;
            return (float)idleSeconds >= limit;
        }
    }

    private struct Layer
    {
        internal StrandPoint Point;
        internal Member Contact;
        internal int Next, Parent, Count, Head, Tail, FirstBead, NextBead;
        internal N3 Motion;
        internal double Volume, MovingVolume;
        internal float Below, Along;
        internal bool WasFlowing, CanStart;
        internal long Group;
    }

    private readonly Dictionary<(int, int, int), int> heads = new();
    private readonly Dictionary<long, int> deposits = new();
    private Layer[] layers = new Layer[64];
    private int count;
    private long nextGroup, nextTrailTag;
    private float largest, threshold, beadSpacing;
    internal bool TrackIdle;

    internal void Clear()
    {
        heads.Clear();
        deposits.Clear();
        Array.Clear(layers, 0, count);
        count = 0;
        largest = 0;
    }

    private static int Cell(float x) => (int)MathF.Floor(x / CellWidth);

    internal void Begin(float entryVolume, float spacing = .5f)
    {
        Clear();
        threshold = entryVolume;
        beadSpacing = spacing;
    }

    internal void Add(StrandPoint point, Member contact)
    {
        contact.HasNeighbor = false;
        if (threshold <= 0 || contact.Pool != Phase.Bead) point.ClearTrail();
        if (threshold <= 0)
        {
            contact.Pool = Phase.Ordinary;
            contact.LastGroup = 0;
            if (!TrackIdle) return;
        }
        if (!point.Visible || !point.Pinned ||
            point.RootPinned || point.Placing || point.Volume <= 0) return;
        if (count == layers.Length) Array.Resize(ref layers, 2 * count);
        layers[count] = new Layer { Point = point, Contact = contact,
            Parent = count, Count = 1, Head = -1, Tail = -1, FirstBead = -1 };
        if (point.TrailTag != 0) deposits[point.TrailTag] = count;
        largest = Math.Max(largest, point.Radius);
        count++;
    }

    private int Root(int i)
    {
        while (layers[i].Parent != i)
        {
            layers[i].Parent = layers[layers[i].Parent].Parent;
            i = layers[i].Parent;
        }
        return i;
    }

    // Link touching drops once, independently of visual width and collision padding.
    private void Connect(int i)
    {
        ref var a = ref layers[i];
        var p = a.Point;
        var at = p.Position;
        float reach = 2 * p.Radius + largest;
        int x0 = Cell(at.X - reach), y0 = Cell(at.Y - reach), z0 = Cell(at.Z - reach);
        int x1 = Cell(at.X + reach), y1 = Cell(at.Y + reach), z1 = Cell(at.Z + reach);
        for (int x = x0; x <= x1; x++)
        for (int y = y0; y <= y1; y++)
        for (int z = z0; z <= z1; z++)
        {
            if (!heads.TryGetValue((x, y, z), out int j)) continue;
            for (; j >= 0; j = layers[j].Next)
            {
                ref var b = ref layers[j];
                float squared = N3.DistanceSquared(at, b.Point.Position);
                if (!StrandPoint.WithinTrail(p.Radius, b.Point.Radius, squared)) continue;
                a.Contact.HasNeighbor = b.Contact.HasNeighbor = true;
                int first = Root(i), second = Root(j);
                if (first == second) continue;
                if (second < first) (first, second) = (second, first);
                layers[second].Parent = first;
                layers[first].Count += layers[second].Count;
                // Every earlier drop is already in this component.
                if (layers[first].Count == i + 1) return;
            }
        }
    }

    internal void Resolve()
    {
        for (int i = 0; i < count; i++)
        {
            Connect(i);
            var at = layers[i].Point.Position;
            var key = (Cell(at.X), Cell(at.Y), Cell(at.Z));
            layers[i].Next = heads.GetValueOrDefault(key, -1);
            heads[key] = i;
        }
        if (threshold <= 0) return;
        // A late contact can join two chains. Sum after all links are final,
        // so each drop contributes exactly once even in a closed loop.
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            group.Volume += layer.Point.Volume;
            group.WasFlowing |= layer.Contact.Pool == Phase.Flowing;
            group.Motion += layer.Contact.SlideDelta * layer.Point.Volume;
            // The trail a pool just left behind must not peel off again when
            // its head separates. A new drop or two newly touching trails can
            // start another pool, using the full volume of all the beads.
            group.CanStart |= layer.Contact.Pool != Phase.Bead || layer.Point.Volume >= threshold ||
                layer.Contact.LastGroup == 0 || layer.Contact.LastGroup != group.Contact.LastGroup;
        }
        // Follow actual surface travel, excluding motion of the wearer. A new
        // pool without history drains downhill. Never pin its leading drop.
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            var c = layer.Contact;
            if (group.Group == 0) group.Group = ++nextGroup;
            c.LastGroup = group.Group;
            if (!group.CanStart || ((group.Count == 1 || !group.WasFlowing) && (float)group.Volume < threshold))
            {
                if (c.Pool == Phase.Flowing) c.Pool = Phase.Ordinary;
                continue;
            }
            layer.Along = group.Motion == N3.Zero ? -layer.Point.Position.Y : N3.Dot(layer.Point.Position, group.Motion);
            if (group.Head < 0 || Ahead(i, group.Head)) group.Head = i;
        }
        // Old trail beads contribute their full volume. Only the choice of
        // the next deposit uses spacing, never the reach of the pool.
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            if (group.Head < 0) continue;
            if (i != group.Head && layer.Point.Volume < threshold)
            {
                if (layer.Contact.Pool == Phase.Bead)
                {
                    layer.NextBead = group.FirstBead;
                    group.FirstBead = i;
                    continue;
                }
                if (group.Tail < 0 || Ahead(group.Tail, i)) group.Tail = i;
            }
            if (i == group.Head || layer.Point.Volume >= threshold) layer.Contact.Pool = Phase.Flowing;
            group.MovingVolume += layer.Point.Volume;
        }
        for (int i = 0; i < count; i++)
        {
            ref var group = ref layers[i];
            if (group.Tail < 0) continue;
            ref var tail = ref layers[group.Tail];
            if (NearBead(tail.Point, group.FirstBead, out long previous)) continue;
            // A small drop can travel beyond ordinary contact in one frame.
            // Keep the preceding tail only if this drop actually touched it
            // before sliding. The normal film break test still applies below.
            if (previous == 0 && tail.Contact.Pool == Phase.Flowing)
                previous = tail.Contact.RecentTail;
            tail.Contact.Pool = Phase.Bead;
            tail.Point.TrailTag = ++nextTrailTag;
            tail.Point.TrailFrom = previous;
            group.MovingVolume -= tail.Point.Volume;
        }
        // A viscous film shears along the surface. Layers next to the base
        // travel slower than the exposed liquid, along the same local slope.
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            layer.Contact.RecentTail = 0;
            if (layer.Contact.Pool == Phase.Bead)
            {
                var p = layer.Point;
                if (p.TrailFrom != 0 && deposits.TryGetValue(p.TrailFrom, out int index))
                {
                    var other = layers[index].Point;
                    if (!StrandPoint.FilmReaches(p.Radius, other.Radius, N3.DistanceSquared(p.Position, other.Position)))
                        p.TrailFrom = 0;
                }
                continue;
            }
            layer.Point.ClearTrail();
            if (group.Head < 0) continue;
            layer.Contact.Pool = Phase.Flowing;
            if (group.Tail >= 0)
            {
                var tail = layers[group.Tail].Point;
                if (tail.TrailTag != 0 && StrandPoint.WithinTrail(layer.Point.Radius, tail.Radius,
                    N3.DistanceSquared(layer.Point.Position, tail.Position)))
                    layer.Contact.RecentTail = tail.TrailTag;
            }
            float depth = (float)((group.Below + .5f * layer.Point.Volume) / group.MovingVolume);
            group.Below += layer.Point.Volume;
            layer.Contact.SpeedScale = 1 + 3 * depth * (2 - depth);
        }
    }

    private bool Ahead(int a, int b)
    {
        ref var x = ref layers[a];
        ref var y = ref layers[b];
        if (x.Along != y.Along) return x.Along > y.Along;
        if (x.Contact.Pool != y.Contact.Pool)
            return x.Contact.Pool == Phase.Flowing || y.Contact.Pool == Phase.Bead;
        if (x.Point.Volume != y.Point.Volume) return x.Point.Volume > y.Point.Volume;
        return x.Point.Age < y.Point.Age;
    }

    private bool NearBead(StrandPoint p, int index, out long previous)
    {
        previous = 0;
        float nearest = float.PositiveInfinity;
        for (; index >= 0; index = layers[index].NextBead)
        {
            var other = layers[index].Point;
            float spacing = (p.Radius + other.Radius) * beadSpacing;
            float d2 = N3.DistanceSquared(p.Position, other.Position);
            if (d2 <= spacing * spacing) return true;
            // Remember only a direct neighbour of the freshly deposited
            // tail, not a remote drop connected through the moving pool.
            if (d2 >= nearest || !StrandPoint.WithinTrail(p.Radius, other.Radius, d2)) continue;
            nearest = d2;
            previous = other.TrailTag;
        }
        return false;
    }
}
