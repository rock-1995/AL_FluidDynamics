using System.Numerics;

namespace AL_FluidDynamics;

internal sealed partial class StrandGeometry
{
    private readonly record struct Bead(StrandPoint Point, float Scale, float Opacity, bool Residual);
    private readonly List<Bead> strays = new();
    private readonly List<StrandPoint> chain = new();
    private bool[] drawn = Array.Empty<bool>();
    private readonly record struct Contact(StrandPoint Point, float Radius, float Opacity, bool Residual, int Tube)
    {
        internal Vector3 Position => Point.Position;
    }
    private readonly List<Contact> contacts = new();
    private readonly Dictionary<long, int> filmContacts = new();
    private int[] components = Array.Empty<int>();
    private int[] previousContact = Array.Empty<int>();

    private static bool Settled(StrandPoint p) => p.Pinned && !p.RootPinned && !p.Placing && !p.Gap;

    private static bool Joined(StrandPoint a, StrandPoint b, float ra, float rb, float d2) =>
        StrandPoint.WithinTrail(ra, rb, d2) ||
        (a.Follows(b) && StrandPoint.FilmReaches(ra, rb, d2));

    private static float TrailWidth(float opening, bool retained)
    {
        if (!retained) return 1 - .2f * Smooth(.5f * opening);
        // Keep a continuous wet film at normal spacing. Only an old pair
        // stretched past its original contact range develops a thin neck.
        float stretch = Math.Clamp(.5f * (opening - 2), 0, 1);
        return MathF.Max(.2f, MathF.Sqrt(1 - stretch * stretch));
    }

    internal void Finish()
    {
        if (strays.Count > 0) JoinBeads();
        if (contacts.Count > 1 && contacts[^1].Tube != 0) JoinContacts();
        contacts.Clear();
        if (sections.Count > 1) ShareCoverage();
    }

    // Start high on each trail, then extend both ends. Following proximity
    // in both directions keeps even a wavy horizontal trail continuous.
    private void JoinBeads()
    {
        strays.Sort(static (a, b) =>
        {
            var x = a.Point.Position;
            var y = b.Point.Position;
            int order = y.Y.CompareTo(x.Y);
            if (order == 0) order = x.X.CompareTo(y.X);
            return order != 0 ? order : x.Z.CompareTo(y.Z);
        });
        if (drawn.Length < strays.Count) drawn = new bool[2 * strays.Count];
        else Array.Clear(drawn, 0, strays.Count);
        float largest = 0;
        foreach (var b in strays) largest = MathF.Max(largest, Radius(b.Point));
        for (int first = 0; first < strays.Count; first++)
        {
            if (drawn[first]) continue;
            var bead = strays[first];
            scale = bead.Scale;
            opacity = bead.Opacity;
            residual = bead.Residual;
            chain.Add(bead.Point);
            drawn[first] = true;
            Extend(first, largest);
            if (chain.Count > 1)
            {
                chain.Reverse();
                Extend(first, largest);
            }
            Trail(chain, 0, chain.Count);
            RecordContacts(chain, 0, chain.Count);
            chain.Clear();
        }
        strays.Clear();
    }

    private void Extend(int cursor, float largest)
    {
        float width = MathF.Min(1, scale);
        while (true)
        {
            var a = strays[cursor].Point;
            int next = -1;
            float nearest = float.PositiveInfinity;
            float reach = width * ((a.TrailTag == 0 ? 2 : 4) * Radius(a) + largest);
            for (int step = 1; step >= -1; step -= 2)
            {
                for (int j = cursor + step; j >= 0 && j < strays.Count; j += step)
                {
                    var other = strays[j];
                    var b = other.Point;
                    if (MathF.Abs(b.Position.Y - a.Position.Y) > reach) break;
                    if (drawn[j] || other.Opacity != opacity || other.Residual != residual ||
                        other.Scale != scale) continue;
                    float d2 = Vector3.DistanceSquared(a.Position, b.Position);
                    if (d2 >= nearest || !Joined(a, b, Radius(a), Radius(b), d2 / (width * width))) continue;
                    nearest = d2;
                    next = j;
                    if (d2 == 0) break;
                }
                if (nearest == 0) break;
            }
            if (next < 0) return;
            chain.Add(strays[next].Point);
            drawn[next] = true;
            cursor = next;
        }
    }

    // Keep the original tubes and their individual tint. Include their interior
    // contacts as well as trail ends, so a third branch can meet either one.
    private void RecordContacts(List<StrandPoint> points, int begin, int end)
    {
        int tube = contacts.Count;
        for (int i = begin; i < end; i++)
        {
            var p = points[i];
            if (Settled(p))
                contacts.Add(new(p, Radius(p) * MathF.Min(1, scale), opacity, residual, tube));
        }
    }

    private int Component(int i)
    {
        while (i != components[i])
        {
            components[i] = components[components[i]];
            i = components[i];
        }
        return i;
    }

    private bool Link(int i, int j, float d2, bool overlap)
    {
        int u = Component(i), v = Component(j);
        if (u == v) return false;
        components[u] = v;
        if (overlap) return true;
        var a = contacts[i];
        var b = contacts[j];
        float small = MathF.Min(a.Radius, b.Radius);
        if (small <= 0) return true;
        float opening = (MathF.Sqrt(d2) - MathF.Max(a.Radius, b.Radius)) / small;
        float r = small * TrailWidth(opening, a.Point.Follows(b.Point));
        PrepareCenters(2);
        centers[0] = a.Position;
        centers[1] = b.Position;
        radii[0] = radii[1] = r;
        residual = a.Residual || b.Residual;
        opacity = a.Opacity < 0 ? b.Opacity : b.Opacity < 0 ? a.Opacity : .5f * (a.Opacity + b.Opacity);
        Tube(2, a.Position, r);
        return true;
    }

    // One connecting neck per union, never a tube for every overlapping pair.
    // Use the same spatial hash as the subsequent optical coverage pass.
    private void JoinContacts()
    {
        if (components.Length < contacts.Count)
        {
            components = new int[contacts.Count * 2];
            previousContact = new int[components.Length];
        }
        float largest = 0;
        int remaining = 0;
        for (int i = 0; i < contacts.Count; i++)
        {
            var c = contacts[i];
            components[i] = c.Tube;
            if (i == c.Tube) remaining++;
            largest = MathF.Max(largest, c.Radius);
        }
        if (largest <= 0) return;
        int Cell(float x) => (int)MathF.Floor(x / (3 * largest));
        heads.Clear();
        filmContacts.Clear();
        for (int i = 0; i < contacts.Count; i++)
        {
            var point = contacts[i].Point;
            if (point.TrailTag != 0) filmContacts[point.TrailTag] = i;
            var at = point.Position;
            var key = (Cell(at.X), Cell(at.Y), Cell(at.Z));
            previousContact[i] = heads.GetValueOrDefault(key, -1);
            heads[key] = i;
        }
        // Union overlapping centres, follow known deposits, then fill short
        // gaps between independent tubes. The longer film reach costs one
        // exact lookup per old edge, not a larger spatial search per drop.
        for (int pass = 0; pass < 3; pass++)
        for (int i = pass == 1 ? 0 : 1; i < contacts.Count; i++)
        {
            var a = contacts[i];
            var at = a.Position;
            if (pass == 1)
            {
                if (a.Point.TrailFrom == 0 || !filmContacts.TryGetValue(a.Point.TrailFrom, out int other)) continue;
                var previous = contacts[other];
                float d2 = Vector3.DistanceSquared(at, previous.Position);
                if (StrandPoint.FilmReaches(a.Radius, previous.Radius, d2) &&
                    Link(i, other, d2, false) && --remaining == 1) return;
                continue;
            }
            float reach = pass == 0 ? a.Radius : 2 * a.Radius + largest;
            int x1 = Cell(at.X + reach), y1 = Cell(at.Y + reach), z1 = Cell(at.Z + reach);
            for (int x = Cell(at.X - reach); x <= x1; x++)
            for (int y = Cell(at.Y - reach); y <= y1; y++)
            for (int z = Cell(at.Z - reach); z <= z1; z++)
            {
                if (!heads.TryGetValue((x, y, z), out int j)) continue;
                for (; j >= 0; j = previousContact[j])
                {
                    if (j >= i) continue;
                    var b = contacts[j];
                    float d2 = Vector3.DistanceSquared(at, b.Position);
                    float small = MathF.Min(a.Radius, b.Radius);
                    if (pass == 0 ? d2 > small * small : !StrandPoint.WithinTrail(a.Radius, b.Radius, d2)) continue;
                    if (Link(i, j, d2, pass == 0) && --remaining == 1) return;
                }
            }
        }
    }

    private void PrepareCenters(int desired)
    {
        if (centers.Length >= desired) return;
        int capacity = Math.Max(64, desired * 2);
        Array.Resize(ref centers, capacity);
        Array.Resize(ref radii, capacity);
    }

    // At a fresh contact keep the original short bridge. Two deposits
    // from one trail can instead share a straight, full-width surface.
    private void Trail(List<StrandPoint> points, int first, int end)
    {
        PrepareCenters(4 * (end - first));
        int n = 0;
        for (int i = first; i < end; i++)
        {
            var at = points[i].Position;
            float radius = scale * Radius(points[i]);
            if (n > 0)
            {
                var previous = centers[n - 1];
                float gap = Vector3.Distance(at, previous);
                if (gap < 1e-6f)
                {
                    radii[n - 1] = MathF.Max(radii[n - 1], radius);
                    continue;
                }
                // Continue into an incoming water jet without two overlapping
                // caps at the impact. Only the free jet has width variation.
                if (!points[i].Pinned) radius *= 1 + style.Variation * Noise(points[i].Coordinate / noiseScale);
                else
                {
                    float prior = radii[n - 1];
                    float small = MathF.Min(prior, radius);
                    float opening = (gap - MathF.Max(prior, radius)) / MathF.Max(small, 1e-6f);
                    bool retained = points[i].Follows(points[i - 1]);
                    if (opening > 0 && !(retained && opening <= 2 && prior == radius))
                    {
                        float neck = small * TrailWidth(opening, retained);
                        float mid = prior / (prior + radius);
                        // Round shoulders ease into the middle of the trail.
                        centers[n] = Vector3.Lerp(previous, at, .5f * mid);
                        radii[n++] = prior + .4f * (neck - prior);
                        centers[n] = Vector3.Lerp(previous, at, mid);
                        radii[n++] = neck;
                        centers[n] = Vector3.Lerp(previous, at, .5f * (1 + mid));
                        radii[n++] = radius + .4f * (neck - radius);
                    }
                }
            }
            centers[n] = at;
            radii[n++] = radius;
        }
        FitBends(n);
        Tube(n, centers[0], radii[0]);
    }
}
