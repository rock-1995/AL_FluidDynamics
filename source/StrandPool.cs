using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Decide the state of all attached drops in the same settled pose. The
// volume test starts a pool. Flowing drops stay together while touching.
internal sealed class StrandPool
{
    private const float Radius = .015f;
    internal enum Phase { Ordinary, Flowing, Bead }
    internal class Member
    {
        internal Phase Pool;
        internal float SpeedScale;
    }

    private struct Layer
    {
        internal object Person, Mesh;
        internal StrandPoint Point;
        internal Member Contact;
        internal int Next, Parent, Count, Bead;
        internal float LocalVolume, MovingVolume, Below;
        internal bool Active;
    }

    private readonly Dictionary<(int, int, int), int> heads = new();
    private Layer[] layers = new Layer[64];
    private int count;
    private float largest, threshold, beadSpacing;

    internal void Clear()
    {
        heads.Clear();
        Array.Clear(layers, 0, count);
        count = 0;
        largest = 0;
    }

    private static int Cell(float x) => (int)MathF.Floor(x / (2 * Radius));

    internal void Begin(float entryVolume, float spacing = .5f)
    {
        Clear();
        threshold = entryVolume;
        beadSpacing = spacing;
    }

    internal void Add(object person, object mesh, StrandPoint point, Member contact)
    {
        if (threshold <= 0)
        {
            contact.Pool = Phase.Ordinary;
            return;
        }
        if (person == null || mesh == null || !point.Visible || !point.Pinned ||
            point.RootPinned || point.Placing || point.Volume <= 0) return;
        if (count == layers.Length) Array.Resize(ref layers, 2 * count);
        layers[count] = new Layer { Person = person, Mesh = mesh, Point = point, Contact = contact,
            LocalVolume = point.Volume, Parent = count, Count = 1, Bead = -1 };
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

    // Visit each pair once. The existing neighbourhood is used for entry
    // volume only. Connectivity uses the two current physical radii, never
    // a travel counter, a visual width setting or the collision padding.
    private void Connect(int i)
    {
        ref var a = ref layers[i];
        var p = a.Point;
        var at = p.Position;
        float reach = Math.Max(Radius, p.Radius + largest);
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
                if (!ReferenceEquals(a.Person, b.Person) || !ReferenceEquals(a.Mesh, b.Mesh) ||
                    N3.Dot(p.Normal, b.Point.Normal) <= 0) continue;
                float squared = N3.DistanceSquared(at, b.Point.Position);
                if (squared <= Radius * Radius)
                {
                    a.LocalVolume += b.Point.Volume;
                    b.LocalVolume += p.Volume;
                }
                float contact = p.Radius + b.Point.Radius;
                if (squared > contact * contact) continue;
                // A moving group can leave its next bead before clearing the
                // previous one. Apply the same distance to two retained beads
                // so their overlap alone does not immediately merge them.
                if (beadSpacing < 1f && (a.Contact.Pool == Phase.Bead || b.Contact.Pool == Phase.Bead))
                {
                    float spacing = contact * beadSpacing;
                    if (squared > spacing * spacing) continue;
                }
                int first = Root(i), second = Root(j);
                if (first == second) continue;
                // Keep the first deposited point as the base of a new mass.
                if (second < first) (first, second) = (second, first);
                layers[second].Parent = first;
                layers[first].Count += layers[second].Count;
                // A dense single pool needs no more pairs once this point
                // is connected to every predecessor and entry is certain.
                if (layers[first].Count == i + 1 &&
                    (a.LocalVolume >= threshold || b.LocalVolume >= threshold ||
                     a.Contact.Pool == Phase.Flowing || b.Contact.Pool == Phase.Flowing)) return;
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
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            group.Active |= layer.LocalVolume >= threshold || layer.Contact.Pool == Phase.Flowing;
            if (group.Bead < 0 && layer.Contact.Pool == Phase.Bead) group.Bead = i;
        }
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            ref var group = ref layers[Root(i)];
            var c = layer.Contact;
            if (!group.Active || group.Count == 1)
            {
                if (c.Pool == Phase.Flowing) c.Pool = Phase.Ordinary;
                continue;
            }
            // Once the moving part passes the spacing threshold, its next
            // innermost drop wets the surface. No new mass or points.
            // Merging two pools also leaves just one base between them.
            if (group.Bead < 0) group.Bead = i;
            c.Pool = group.Bead == i ? Phase.Bead : Phase.Flowing;
            if (c.Pool == Phase.Flowing) group.MovingVolume += layer.Point.Volume;
        }
        // A viscous film shears along the surface. Layers next to the base
        // travel slower than the exposed liquid, along the same local slope.
        for (int i = 0; i < count; i++)
        {
            ref var layer = ref layers[i];
            if (layer.Contact.Pool != Phase.Flowing) continue;
            ref var group = ref layers[Root(i)];
            float depth = (group.Below + .5f * layer.Point.Volume) / group.MovingVolume;
            group.Below += layer.Point.Volume;
            layer.Contact.SpeedScale = 1 + 3 * depth * (2 - depth);
        }
    }
}
