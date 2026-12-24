using System.Numerics;

namespace AL_FluidDynamics;

// Mesh index buffers generally put neighboring faces together. The bounds enclose
// the actual posed vertices of each block, so pruning preserves the closest face.
internal sealed class TriangleLookup
{
    private const int BlockSize = 32 * 3;
    private readonly int[] indices;
    private readonly (Vector3 min, Vector3 max)[] blocks;
    private const int BlocksPerGroup = 8;
    private readonly (Vector3 min, Vector3 max)[] groups;
    private readonly Vector3[] vertices;
    private int lastBlock;

    internal TriangleLookup(int[] indices, Vector3[] vertices)
        : this(indices, vertices, false) { }

    internal TriangleLookup(int[] indices, Vector3[] vertices, bool skin)
    {
        this.indices = indices;
        this.vertices = vertices;
        blocks = new (Vector3, Vector3)[(indices.Length + BlockSize - 1) / BlockSize];
        if (skin) groups = new (Vector3, Vector3)[(blocks.Length + BlocksPerGroup - 1) / BlocksPerGroup];
    }

    internal void Refit()
    {
        for (int block = 0; block < blocks.Length; block++)
        {
            int first = block * BlockSize, end = Math.Min(first + BlockSize, indices.Length);
            Vector3 min = vertices[indices[first]], max = min;
            for (int i = first + 1; i < end; i++)
            {
                var vertex = vertices[indices[i]];
                min = Vector3.Min(min, vertex);
                max = Vector3.Max(max, vertex);
            }
            blocks[block] = (min, max);
        }
        if (groups == null) return;
        for (int i = 0; i < groups.Length; i++)
        {
            int begin = i * BlocksPerGroup, end = Math.Min(blocks.Length, begin + BlocksPerGroup);
            var (min, max) = blocks[begin];
            for (int b = begin + 1; b < end; b++)
            {
                min = Vector3.Min(min, blocks[b].min);
                max = Vector3.Max(max, blocks[b].max);
            }
            groups[i] = (min, max);
        }
    }

    internal int Find(Vector3 point, ref float best, out Vector3 bary)
    {
        int face = -1;
        bary = default;
        if (blocks.Length == 0) return face;
        int seed = lastBlock;
        Search(seed, point, ref best, ref face, ref bary);
        if (groups == null)
        {
            for (int i = 0; i < blocks.Length; i++)
                if (i != seed) Search(i, point, ref best, ref face, ref bary);
        }
        else
        {
            for (int i = 0; i < groups.Length; i++)
            {
                var (min, max) = groups[i];
                if (Vector3.DistanceSquared(point, Vector3.Clamp(point, min, max)) > best) continue;
                int begin = i * BlocksPerGroup, end = Math.Min(blocks.Length, begin + BlocksPerGroup);
                for (int b = begin; b < end; b++)
                    if (b != seed) Search(b, point, ref best, ref face, ref bary);
            }
        }
        return face;
    }

    // The nearest face to a bound point is always its own. Search over
    // facing sheets instead. A hand and the torso can share one mesh.
    internal int Opposite(Vector3 point, Vector3 normal, int x, int y, int z,
        ref float best, out Vector3 bary)
    {
        int face = -1;
        bary = default;
        for (int block = 0; block < blocks.Length; block++)
        {
            var (min, max) = blocks[block];
            if (Vector3.DistanceSquared(point, Vector3.Clamp(point, min, max)) > best) continue;
            int first = block * BlockSize, stop = Math.Min(first + BlockSize, indices.Length);
            for (int i = first; i < stop; i += 3)
            {
                int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                if (ia == x || ia == y || ia == z || ib == x || ib == y || ib == z ||
                    ic == x || ic == y || ic == z) continue;
                var a = vertices[ia];
                var ab = vertices[ib] - a;
                var ac = vertices[ic] - a;
                var cross = Vector3.Cross(ab, ac);
                if (Vector3.Dot(normal, cross) >= 0) continue;
                var weights = ClosestWeights(point - a, ab, ac);
                var gap = a + ab * weights.Y + ac * weights.Z - point;
                float distance = gap.LengthSquared();
                if (!(distance < best)) continue;
                // Allow coincident sheets at contact, but not a back wall
                // through the skin, or the inside of a thin garment.
                const float epsilon = .000005f;
                if (Vector3.Dot(normal, gap) < -epsilon ||
                    Vector3.Dot(cross, gap) > epsilon * cross.Length()) continue;
                best = distance;
                bary = weights;
                face = i;
            }
        }
        return face;
    }

    // A separating plane at the nearest point of a convex triangle gives a
    // lower bound on time of impact. Advance to it until contact, including
    // edge and vertex hits. All distances are in world metres.
    internal int Sweep(Vector3 origin, Vector3 delta, float radius, ref float fraction, out Vector3 bary)
    {
        int hit = -1;
        bary = default;
        Vector3 pad = new(radius + .000005f);
        Vector3 end = origin + delta * fraction;
        Vector3 lo = Vector3.Min(origin, end) - pad, hi = Vector3.Max(origin, end) + pad;
        for (int block = 0; block < blocks.Length; block++)
        {
            var (min, max) = blocks[block];
            if (max.X < lo.X || max.Y < lo.Y || max.Z < lo.Z ||
                min.X > hi.X || min.Y > hi.Y || min.Z > hi.Z) continue;
            int first = block * BlockSize, stop = Math.Min(first + BlockSize, indices.Length);
            for (int i = first; i < stop; i += 3)
            {
                var a = vertices[indices[i]];
                var ab = vertices[indices[i + 1]] - a;
                var ac = vertices[indices[i + 2]] - a;
                if (Vector3.Cross(ab, ac).LengthSquared() == 0) continue;
                float t = 0;
                while (t <= fraction)
                {
                    var q = origin - a + delta * t;
                    var w = ClosestWeights(q, ab, ac);
                    var d = q - ab * w.Y - ac * w.Z;
                    float distance = d.Length();
                    if (distance <= radius + .000005f)
                    {
                        bary = w;
                        fraction = t;
                        hit = i;
                        if (t == 0) return hit;
                        break;
                    }
                    float approach = -Vector3.Dot(delta, d);
                    if (approach <= 0) break;
                    float next = t + (distance - radius) * distance / approach;
                    if (next <= t) break;
                    t = next;
                }
            }
        }
        return hit;
    }

    private void Search(int block, Vector3 p, ref float best, ref int face, ref Vector3 bary)
    {
        var (min, max) = blocks[block];
        if (Vector3.DistanceSquared(p, Vector3.Clamp(p, min, max)) > best) return;
        int start = block * BlockSize, end = Math.Min(start + BlockSize, indices.Length);
        for (int i = start; i < end; i += 3)
        {
            var a = vertices[indices[i]];
            var b = vertices[indices[i + 1]];
            var c = vertices[indices[i + 2]];
            if (groups != null)
            {
                var lo = Vector3.Min(a, Vector3.Min(b, c));
                var hi = Vector3.Max(a, Vector3.Max(b, c));
                if (Vector3.DistanceSquared(p, Vector3.Clamp(p, lo, hi)) > best) continue;
            }
            var ab = b - a;
            var ac = c - a;
            var cross = Vector3.Cross(ab, ac);
            if (cross.LengthSquared() == 0) continue;
            var weights = ClosestWeights(p - a, ab, ac);
            float distance = Vector3.DistanceSquared(p, a + ab * weights.Y + ac * weights.Z);
            if (!(distance < best)) continue;
            best = distance;
            bary = weights;
            face = i;
            lastBlock = block;
        }
    }

    // Closest point in the triangle's vertex, edge or interior Voronoi region.
    private static Vector3 ClosestWeights(Vector3 ap, Vector3 ab, Vector3 ac)
    {
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return Vector3.UnitX;
        var bp = ap - ab;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return Vector3.UnitY;
        float vc = d1*d4 - d3*d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        { float t = d1 / (d1 - d3); return new(1-t, t, 0); }
        var cp = ap - ac;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return Vector3.UnitZ;
        float vb = d5*d2 - d1*d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        { float t = d2 / (d2 - d6); return new(1-t, 0, t); }
        float va = d3*d6 - d5*d4;
        if (va <= 0 && d4 >= d3 && d5 >= d6)
        { float t = (d4 - d3) / (d4 - d3 + d5 - d6); return new(0, 1-t, t); }
        float inv = 1 / (va + vb + vc);
        return new(va*inv, vb*inv, vc*inv);
    }
}
