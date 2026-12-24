using System.Numerics;

namespace AL_FluidDynamics;

// One physical vertex and triangle namespace. The individual index ranges
// retain their renderer and canvas slot for painting and scene restoration.
internal sealed class SkinTopology
{
    internal readonly Vector3[] Positions;
    internal readonly int[][] Indices, Nodes;
    private readonly int[] first, parts, opposite;
    private readonly TriangleLookup[] lookups;
    internal Func<int, bool> Sample;
    internal int Part(int face) => parts[face];
    internal int First(int part) => first[part];
    internal int Neighbor(int face, int corner) => opposite[3 * face + corner] / 3;

    // A single face mesh can contain several sheets almost on top of one
    // another. Carry the remaining tangent displacement across a shared edge,
    // never to an unrelated eyelid or lip selected by a nearest-point search.
    internal void WalkFace(int[] triangles, Func<int, Vector3> vertex, ref int offset,
        ref Vector3 weights, Vector3 step)
    {
        static float Fraction(float w, float d) => d < -w ? -w / d : 1;
        static float Component(Vector3 w, int k) => k == 0 ? w.X : k == 1 ? w.Y : w.Z;
        static Vector3 Edge(int corner, float first, float second) => corner switch
        {
            0 => new(0, first, second), 1 => new(second, 0, first), _ => new(first, second, 0)
        };
        int stalled = -1;
        while (true)
        {
            var a = vertex(triangles[offset]);
            var b = vertex(triangles[offset + 1]) - a;
            var c = vertex(triangles[offset + 2]) - a;
            var n = Vector3.Cross(b, c);
            float square = n.LengthSquared();
            if (square == 0) return;
            var gradient = Vector3.Cross(n, step) / square;
            float y = Vector3.Dot(gradient, c), z = -Vector3.Dot(gradient, b);
            var delta = new Vector3(-y - z, y, z);
            float tx = Fraction(weights.X, delta.X), ty = Fraction(weights.Y, delta.Y), tz = Fraction(weights.Z, delta.Z);
            float t = Math.Min(tx, Math.Min(ty, tz));
            if (t >= 1)
            {
                var w = Vector3.Max(Vector3.Zero, weights + delta);
                weights = w / (w.X + w.Y + w.Z);
                return;
            }
            // A step through a vertex can visit several triangles at zero
            // distance. End the search when it returns to the same face.
            if (t > 0) stalled = -1;
            else if (stalled == offset) return;
            else if (stalled < 0) stalled = offset;
            int exit = tx <= ty && tx <= tz ? 0 : ty <= tz ? 1 : 2;
            int first = (exit + 1) % 3, second = (exit + 2) % 3;
            var at = Vector3.Max(Vector3.Zero, weights + t * delta);
            float u = Component(at, first), v = Component(at, second);
            if (!(u + v > 0)) return;
            weights = Edge(exit, u, v) / (u + v);
            int other = opposite[offset + exit];
            if (other < 0) return;
            var from = vertex(triangles[offset + first]);
            var axis = Vector3.Normalize(vertex(triangles[offset + second]) - from);
            var inward = vertex(triangles[other]) - from;
            inward -= axis * Vector3.Dot(inward, axis);
            if (inward.LengthSquared() == 0) return;
            var outward = Vector3.Cross(axis, Vector3.Normalize(n));
            step = (1 - t) * (axis * Vector3.Dot(step, axis) + Vector3.Normalize(inward) * Vector3.Dot(step, outward));
            offset = other - other % 3;
            weights = Edge(other % 3, v, u) / (u + v);
        }
    }

    private static int Root(int[] parent, int v)
    {
        while (parent[v] != v)
        {
            parent[v] = parent[parent[v]];
            v = parent[v];
        }
        return v;
    }

    internal SkinTopology(Vector3[][] vertices, int[][] triangles, Vector2[][] uv, bool posed = false)
    {
        int count = vertices.Length;
        first = new int[count];
        Nodes = new int[count][];
        Indices = new int[count][];
        int total = vertices.Sum(a => a.Length);
        int faces = triangles.Sum(a => a.Length) / 3;
        Positions = new Vector3[total];
        var tex = posed ? new Vector2[total] : null;
        var parent = new int[total];
        var indices = new int[3 * faces];
        parts = new int[faces];
        lookups = new TriangleLookup[count];
        opposite = new int[indices.Length];
        Array.Fill(opposite, -3);
        int offset = 0, at = 0;
        for (int p = 0; p < count; p++)
        {
            first[p] = at / 3;
            var input = vertices[p];
            input.CopyTo(Positions, offset);
            if (posed && uv?[p]?.Length == input.Length) uv[p].CopyTo(tex, offset);
            Nodes[p] = new int[input.Length];
            for (int v = 0; v < input.Length; v++) parent[offset + v] = offset + v;
            Indices[p] = new int[triangles[p].Length];
            Array.Fill(parts, p, first[p], triangles[p].Length / 3);
            foreach (int i in triangles[p]) indices[at++] = i + offset;
            offset += input.Length;
        }

        int From(int e) => indices[e / 3 * 3 + (e + 1) % 3];
        int To(int e) => indices[e / 3 * 3 + (e + 2) % 3];
        void Pair(int e, int f)
        {
            opposite[e] = f;
            opposite[f] = e;
        }
        // Pair ordinary indexed edges first. Only the remaining open edges
        // can be seams, including duplicated vertices along UV cuts.
        var open = new Dictionary<(int, int), int>();
        for (int e = 0; e < indices.Length; e++)
        {
            int a = From(e), b = To(e);
            if (a == b) continue;
            if (open.Remove((b, a), out int f)) Pair(e, f);
            else open.TryAdd((a, b), e);
        }
        var border = new (float y, int edge)[open.Count];
        int n = 0;
        foreach (int e in open.Values)
            border[n++] = ((Positions[From(e)].Y + Positions[To(e)].Y) * .5f, e);
        Array.Sort(border);
        // Bind vertices differ by a few import rounding bits. With only a
        // skinned pose available, also require matching UVs across pieces.
        float tolerance = posed ? .01f : .0001f;
        bool Match(int a, int b, bool different)
        {
            if (Vector3.DistanceSquared(Positions[a], Positions[b]) > tolerance * tolerance) return false;
            if (!posed) return true;
            if (!different) return Vector3.DistanceSquared(Positions[a], Positions[b]) <= 1e-8f;
            return Vector2.DistanceSquared(tex[a], tex[b]) <= 1e-6f;
        }
        var mates = new int[n];
        Array.Fill(mates, -1);
        for (int a = 0; a < n; a++)
        for (int b = a + 1; b < n && border[b].y - border[a].y <= tolerance; b++)
        {
            int e = border[a].edge, f = border[b].edge;
            bool different = parts[e / 3] != parts[f / 3];
            if (!Match(From(e), To(f), different) || !Match(To(e), From(f), different)) continue;
            mates[a] = mates[a] == -1 ? b : -2;
            mates[b] = mates[b] == -1 ? a : -2;
        }
        for (int a = 0; a < n; a++)
        {
            int b = mates[a];
            if (b <= a || mates[b] != a) continue;
            int e = border[a].edge, f = border[b].edge;
            Pair(e, f);
            parent[Root(parent, From(f))] = Root(parent, To(e));
            parent[Root(parent, To(f))] = Root(parent, From(e));
        }
        offset = 0;
        for (int p = 0; p < count; p++)
        {
            var map = Nodes[p];
            for (int i = 0; i < map.Length; i++) map[i] = Root(parent, offset + i);
            for (int i = 0; i < triangles[p].Length; i++) Indices[p][i] = map[triangles[p][i]];
            offset += map.Length;
        }
    }

    // One array of physical positions, with a spatial index per original
    // section so a local collision only needs the section it intersects.
    internal TriangleLookup Lookup(int part)
    {
        if (lookups[part] == null) Refit(part);
        return lookups[part];
    }

    internal void Refit(int part)
    {
        lookups[part] ??= new TriangleLookup(Indices[part], Positions, true);
        lookups[part].Refit();
    }

    // Seed a crossing from the connected side of the edge. A closer point
    // anywhere on this skin can still win, including on another limb.
    internal int Find(int face, Vector3 target, ref float best, out Vector3 weights, int exit = -1)
    {
        int next = exit >= 0 ? Neighbor(face, exit) : -1;
        int start = parts[next >= 0 ? next : face], hit = -1;
        weights = default;
        for (int i = 0; i < first.Length; i++)
        {
            int p = (start + i) % first.Length;
            if (Sample != null && !Sample(p)) continue;
            int local = Lookup(p).Find(target, ref best, out var w);
            if (local < 0) continue;
            weights = w;
            hit = first[p] + local / 3;
            if (best == 0) break;
        }
        return hit;
    }
}
