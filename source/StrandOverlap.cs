using System.Numerics;

namespace AL_FluidDynamics;

internal sealed partial class StrandGeometry
{
    // At a shared outlet or in a pool the same space can contain several
    // translucent tubes. Estimate their local overlap from the actual mesh
    // after stretch, noise and end shaping. Never count multiple samples
    // along the same continuous tube as separate layers.
    private readonly record struct Section(Vector3 At, float Radius, int Tube, int Start, int End);
    private readonly List<Section> sections = new();
    private readonly Dictionary<(int, int, int), int> heads = new();
    private int[] links = Array.Empty<int>();
    private (int sample, float value)[] contribution = Array.Empty<(int, float)>();

    private void RecordSections(int n, Vector3 p, float r, int cap)
    {
        int tube = sections.Count;
        int start = Vertices;
        int edge = 1 + (cap - 1) * circle.Length;
        for (int j = 0; j < n; j++)
        {
            int end = start + circle.Length + (j == 0 ? edge : 0) + (j == n - 1 ? edge : 0);
            sections.Add(new(j == 0 ? p : centers[j], j == 0 ? r : radii[j], tube, start, end));
            start = end;
        }
    }

    private void ShareCoverage()
    {
        if (sections[^1].Tube == 0) return;
        if (links.Length < sections.Count)
        {
            links = new int[sections.Count * 2];
            contribution = new (int, float)[links.Length];
        }
        else Array.Clear(contribution, 0, sections.Count);
        heads.Clear();
        float largest = 0;
        foreach (var s in sections) largest = MathF.Max(largest, s.Radius);
        if (largest <= 0) return;
        int Cell(float f) => (int)MathF.Floor(f / (largest * 2));
        for (int i = 0; i < sections.Count; i++)
        {
            var p = sections[i].At;
            var key = (Cell(p.X), Cell(p.Y), Cell(p.Z));
            links[i] = heads.GetValueOrDefault(key, -1);
            heads[key] = i;
        }
        for (int i = 0; i < sections.Count; i++)
        {
            var a = sections[i];
            var p = a.At;
            float reach = a.Radius + largest;
            float own = a.Radius * a.Radius, total = own;
            int x1 = Cell(p.X + reach), y1 = Cell(p.Y + reach), z1 = Cell(p.Z + reach);
            for (int x = Cell(p.X - reach); x <= x1; x++)
            for (int y = Cell(p.Y - reach); y <= y1; y++)
            for (int z = Cell(p.Z - reach); z <= z1; z++)
            {
                if (!heads.TryGetValue((x, y, z), out int j)) continue;
                for (; j >= 0; j = links[j])
                {
                    var b = sections[j];
                    if (a.Tube == b.Tube) continue;
                    float d2 = Vector3.DistanceSquared(p, b.At);
                    float contact = a.Radius + b.Radius;
                    if (d2 >= contact * contact) continue;
                    float overlap = 1 - d2 / (contact * contact);
                    float area = b.Radius * b.Radius * overlap * overlap;
                    ref var other = ref contribution[b.Tube];
                    if (other.sample != i + 1) other = (i + 1, 0);
                    if (area <= other.value) continue;
                    total += area - other.value;
                    other.value = area;
                }
            }
            if (total <= own) continue;
            // The optical shader does not use a normal map. Tangent.w carries
            // this section's share of the total optical depth (normally 1).
            float share = own / total;
            for (int v = a.Start; v < a.End; v++) Tangents[v].W = share;
        }
    }
}
