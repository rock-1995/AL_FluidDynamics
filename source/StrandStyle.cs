using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AL_FluidDynamics;

// All geometry is in metres. Only the renderer reads these values, so changing
// the apparent thickness or number of samples never changes collision or mass.
internal struct StrandStyle
{
    internal int Sides, Samples;
    internal float Width, Anchor, Tip, Thinning, Variation, NoiseMin, NoiseMax;
    internal float Amplitude, Frequency, Wavelength, Lifetime;
}

// A sphere in view space supplies the same soft fill and highlight for
// either side of the liquid. No UV seam or camera-facing polygon is needed.
internal static class StrandSurface
{
    internal static void Project(ReadOnlySpan<Vector3> normals, Span<Vector2> uv, Vector3 right, Vector3 up)
    {
        right *= .5f;
        up *= .5f;
        for (int i = 0; i < normals.Length; i++)
        {
            var n = normals[i];
            uv[i] = new(.5f + Vector3.Dot(n, right), .5f + Vector3.Dot(n, up));
        }
    }

    // Linear RGB only. In particular neither rim nor specular alters alpha.
    internal static Vector3 Shade(float x, float y, bool original, float gloss, float mirror)
    {
        float z = MathF.Sqrt(MathF.Max(0, 1 - x * x - y * y));
        float rim = 1 - z;
        float edge = rim * rim * rim;
        float fill = original ? .44f + .20f * z : .56f + .19f * z;
        float shine = MathF.Exp(-105 * (x + .32f) * (x + .32f) - 6 * (y - .14f) * (y - .14f));
        float soft = MathF.Exp(-28 * (x - .62f) * (x - .62f) - 4 * (y + .06f) * (y + .06f));
        var tint = original ? new Vector3(.94f, .98f, 1) : Vector3.One;
        return Vector3.Min(Vector3.One, fill * tint + new Vector3(
            gloss * (.061f * shine + .019f * soft) + mirror * (.18f * edge + .05f * soft)));
    }
}

internal sealed partial class StrandGeometry
{
    internal Vector3[] Positions = Array.Empty<Vector3>(), Normals = Array.Empty<Vector3>();
    internal Vector4[] Tangents = Array.Empty<Vector4>();
    internal Vector2[] CrossSection = Array.Empty<Vector2>();
    internal int[] Indices = Array.Empty<int>();
    internal int Vertices, Count;
    private StrandStyle style;
    private Vector2[] circle = Array.Empty<Vector2>();
    private Vector3[] centers = Array.Empty<Vector3>();
    private float[] radii = Array.Empty<float>(), arc = Array.Empty<float>();
    private float seed, noiseScale, clock, scale;
    private const float Tau = 2 * MathF.PI;

    internal void Begin(StrandStyle value)
    {
        Vertices = Count = 0;
        strays.Clear();
        contacts.Clear();
        sections.Clear();
        residual = false;
        style = value;
        if (circle.Length == value.Sides) return;
        circle = new Vector2[value.Sides];
        for (int i = 0; i < circle.Length; i++)
        {
            float t = Tau * i / circle.Length;
            circle[i] = new(MathF.Cos(t), MathF.Sin(t));
        }
    }

    private float opacity;
    private bool residual;

    internal void UseDepositStyle(StrandStyle value)
    {
        // All tubes in one submission share the same ring layout.
        value.Sides = style.Sides;
        style = value;
    }

    internal void Add(StrandSolver solver, float fade, float whiteOpacity = -1)
    {
        if (fade <= 0) return;
        opacity = whiteOpacity;
        residual = solver.Settings.Residual;
        scale = style.Width * fade;
        clock = solver.Age * style.Frequency;
        uint id = unchecked((uint)RuntimeHelpers.GetHashCode(solver) * 2654435761u);
        seed = (id >> 16) * (256f / 65536);
        noiseScale = style.NoiseMin + (style.NoiseMax - style.NoiseMin) * ((id & 65535) / 65535f);
        var points = solver.Points;
        int i = 0;
        while (i < points.Count)
        {
            if (!points[i].Visible || Radius(points[i]) <= 0) { i++; continue; }
            int begin = i++;
            while (i < points.Count && points[i].Visible && !points[i].BreakBefore && !points[i].Gap && Radius(points[i]) > 0) i++;
            // Draw the short gap to the outlet only while ejecting. Its
            // zero-mass root stays disconnected in the physics solver.
            float outlet = 0;
            if (begin == 1 && solver.Settings.FreeJet && solver.Emitting && solver.JetReaches(points[0].Position)
                && ReachesOutlet(points, i, solver.Settings.MaxStrandLength))
            {
                outlet = Radius(points[1]);
                begin = 0;
            }
            var start = points[begin];
            if (i - begin == 1 && Settled(start))
                strays.Add(new(start, scale, opacity, residual));
            else
            {
                Fragment(points, begin, i, outlet, solver.SurfaceLeak);
                RecordContacts(points, begin, i);
            }
        }
    }

    // The short connection to a camera nozzle is visual only, but including
    // it must not take a visible jet past its length limit.
    private static bool ReachesOutlet(List<StrandPoint> points, int end, float limit)
    {
        float length = 0;
        for (int i = 1; i < end; i++)
            length += Vector3.Distance(points[i - 1].Position, points[i].Position);
        return length <= limit && limit > 0;
    }

    private static float Radius(StrandPoint point) => point.Radius * point.Fade;

    // Water has no links in the solver. A jet or overlapping drops may
    // share a visible surface without transferring tension or velocity.
    internal void AddWater(List<StrandPoint> points)
    {
        opacity = 0;
        residual = false;
        scale = style.Width;
        seed = 0;
        noiseScale = style.NoiseMin;
        int first = 0;
        while (first < points.Count)
        {
            int end = first + 1;
            while (end < points.Count && !points[end].BreakBefore) end++;
            if (points[first].Pinned) Trail(points, first, end);
            else Fragment(points, first, end, 0);
            RecordContacts(points, first, end);
            first = end;
        }
    }

    private static float Smooth(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    // Interpolate lattice values in the material coordinate. This avoids
    // crawling width noise when new points enter at the root.
    private static float Lattice(int i)
    {
        uint h = unchecked((uint)i * 0x9E3779B9u);
        h = unchecked((h ^ (h >> 16)) * 0x85ebca6bu);
        return (h >> 8) * (2f / 16777216) - 1;
    }

    private static float Noise(float x)
    {
        int i = (int)MathF.Floor(x);
        float a = Lattice(i);
        return a + Smooth(x - i) * (Lattice(i + 1) - a);
    }

    private static Vector3 Unit(Vector3 x, Vector3 fallback) =>
        x.LengthSquared() > 1e-14f ? Vector3.Normalize(x) : fallback;

    private static Vector3 Side(Vector3 axis) =>
        Vector3.Normalize(Vector3.Cross(axis, MathF.Abs(axis.Y) < .9f ? Vector3.UnitY : Vector3.UnitX));

    private float Envelope(StrandPoint p) =>
        p.Pinned || style.Lifetime <= 0 ? 0 : 1 - Smooth(p.Age / style.Lifetime);

    private float Neck(List<StrandPoint> points, int i, int first, int end)
    {
        float s = MathF.Max(1, i == first ? 1 : points[i].Stretch);
        if (i + 1 < end) s = MathF.Max(s, points[i + 1].Stretch);
        return MathF.Max(.25f, MathF.Pow(s, -style.Thinning));
    }

    private void Fragment(List<StrandPoint> points, int first, int end, float outlet, bool surfaceLeak = false)
    {
        int n = end - first;
        if (arc.Length < n) Array.Resize(ref arc, Math.Max(32, n * 2));
        float length = 0;
        for (int i = 1; i < n; i++)
        {
            length += Vector3.Distance(points[first + i].Position, points[first + i - 1].Position);
            arc[i] = length;
        }
        var start = points[first];
        if (n == 1 || length < 1e-6f)
        {
            float r = Radius(start);
            for (int i = first + 1; i < end; i++) r = MathF.Max(r, Radius(points[i]));
            Tube(1, start.Position, r * scale);
            return;
        }

        // Preserve every bend and pin. Distribute the remaining samples along
        // arc length, skipping redundant rings on very short fragments.
        int extras = Math.Max(0, Math.Min(style.Samples, 1 + (int)MathF.Ceiling(length * 8 / style.Wavelength)) - n);
        PrepareCenters(n + extras);
        var axis = Unit(points[end - 1].Position - start.Position, Vector3.UnitY);
        var u = Side(axis);
        var v = Vector3.Cross(axis, u);
        int count = 0, allocated = 0;
        float neck = Neck(points, first, first, end);
        for (int i = 1; i < n; i++)
        {
            var a = points[first + i - 1];
            var b = points[first + i];
            float next = Neck(points, first + i, first, end);
            int total = (int)MathF.Round(extras * (arc[i] / length));
            int steps = 1 + total - allocated;
            allocated = total;
            float wa = Envelope(a), wb = Envelope(b);
            float ra = (i == 1 && outlet > 0 ? outlet : Radius(a)) * scale, rb = Radius(b) * scale;
            // A deposited trail already has the width of the liquid. Avoid
            // swelling every interior pin. On free sections let the end
            // shaping return as a clear neck opens between the packets.
            float span = arc[i] - arc[i - 1];
            float shape = 1;
            if (a.TrailTag != 0 && b.TrailTag != 0) shape = 0;
            else if (surfaceLeak)
            {
                float small = MathF.Min(Radius(a), Radius(b));
                shape = a.Pinned && b.Pinned ? 0 :
                    Smooth((span - Radius(a) - Radius(b)) / MathF.Max(1e-6f, small));
            }
            for (int j = i == 1 ? 0 : 1; j <= steps; j++)
            {
                float t = (float)j / steps;
                float s = a.Coordinate + (b.Coordinate - a.Coordinate) * t;
                var p = Vector3.Lerp(a.Position, b.Position, t);
                float amp = style.Amplitude * (wa + (wb - wa) * t);
                if (amp > 0)
                {
                    float k = s / style.Wavelength;
                    float phase = Tau * (k - clock);
                    float offset = Noise(k + seed + 17);
                    p += amp * (u * MathF.Sin(phase + offset) + .5f * v * MathF.Sin(.73f * phase + offset + 1.7f));
                }
                float radius = ra + (rb - ra) * t;
                if (shape > 0)
                {
                    float d = span * t;
                    float width = neck + (next - neck) * t;
                    if ((a.Pinned || i == 1) && !(i == 1 && outlet > 0))
                        width = Bulge(width, a.Pinned ? style.Anchor : style.Tip, d, ra);
                    if (b.Pinned || i == n - 1)
                        width = Bulge(width, b.Pinned ? style.Anchor : style.Tip, span - d, rb);
                    float shaped = radius * width * (1 + style.Variation * Noise(s / noiseScale + seed));
                    radius = shape == 1 ? shaped : radius + shape * (shaped - radius);
                }
                if (count > 0 && Vector3.DistanceSquared(p, centers[count - 1]) < 1e-12f)
                {
                    radii[count - 1] = MathF.Max(radii[count - 1], radius);
                    continue;
                }
                centers[count] = p;
                radii[count++] = radius;
            }
            neck = next;
        }
        FitBends(count);
        Tube(count, centers[0], radii[0]);
    }

    // At a bend a ring reaches r*sin(turn/2) along each adjoining segment.
    // Fit adjacent rings in that space so tight folds don't turn inside out.
    private void FitBends(int n)
    {
        if (n < 3) return;
        var left = centers[1] - centers[0];
        float distance = left.Length(), previous = 0;
        left /= distance;
        for (int i = 1; i < n; i++)
        {
            var right = i + 1 < n ? centers[i + 1] - centers[i] : left;
            float next = right.Length();
            right /= next;
            float reach = i + 1 < n ? .5f * radii[i] * (right - left).Length() : 0;
            if (previous + reach > distance)
            {
                float fraction = distance / (previous + reach);
                if (previous > 0) radii[i - 1] *= fraction;
                if (reach > 0) radii[i] *= fraction;
                reach *= fraction;
            }
            left = right;
            distance = next;
            previous = reach;
        }
    }

    private static float Bulge(float width, float factor, float d, float r) =>
        width + (factor - width) * (1 - Smooth(d / MathF.Max(.002f, 3 * factor * r)));

    private void Reserve(int rings)
    {
        int vertices = Vertices + 2 + rings * circle.Length;
        int indices = Count + 6 * rings * circle.Length;
        if (vertices > Positions.Length)
        {
            int capacity = Math.Max(vertices, Math.Max(1024, Positions.Length * 2));
            Array.Resize(ref Positions, capacity);
            Array.Resize(ref Normals, capacity);
            Array.Resize(ref Tangents, capacity);
            Array.Resize(ref CrossSection, capacity);
        }
        if (indices > Indices.Length) Array.Resize(ref Indices, Math.Max(indices, Math.Max(6144, Indices.Length * 2)));
    }

    private void Vertex(Vector3 p, Vector3 normal, Vector3 tangent, float radius)
    {
        Positions[Vertices] = p;
        Normals[Vertices] = normal;
        // UV0 carries radius in millimetres. A round cap retains the sphere
        // radius up to the pole, even where the ring itself closes to a point.
        CrossSection[Vertices] = new(radius * 1000f, opacity);
        Tangents[Vertices++] = new(tangent, 1);
    }

    private void Face(int a, int b, int c)
    {
        Indices[Count++] = a;
        Indices[Count++] = b;
        Indices[Count++] = c;
    }

    private void Ring(Vector3 center, Vector3 axis, Vector3 u, float r, float slope, bool join, float radius)
    {
        Vector3 v = Vector3.Cross(axis, u);
        float inv = 1 / MathF.Sqrt(1 + slope * slope);
        int baseIndex = Vertices, m = circle.Length;
        for (int j = 0; j < m; j++)
        {
            var c = circle[j];
            var radial = c.X * u + c.Y * v;
            Vertex(center + r * radial, (radial - slope * axis) * inv, c.X * v - c.Y * u, radius);
            int a = baseIndex + j, b = baseIndex + (j + 1) % m;
            if (join)
            {
                Face(a - m, b - m, a);
                Face(a, b - m, b);
            }
            else Face(baseIndex - 1, b, a);
        }
    }

    private void Tube(int n, Vector3 p, float r)
    {
        int cap = Math.Max(2, (circle.Length + 3) / 4);
        if (residual) RecordSections(n, p, r, cap);
        Reserve(n + 2 * (cap - 1));
        var axis = n > 1 ? Unit(centers[1] - p, Vector3.UnitY) : Vector3.UnitY;
        var u = Side(axis);
        Vertex(p - r * axis, -axis, u, r);
        for (int j = cap - 1; j > 0; j--)
        {
            float a = j * MathF.PI / (2 * cap);
            Ring(p - r * MathF.Sin(a) * axis, axis, u, r * MathF.Cos(a), MathF.Tan(a), j != cap - 1, r);
        }
        for (int i = 0; i < n; i++)
        {
            float slope = 0;
            if (n > 1)
            {
                p = centers[i];
                r = radii[i];
                var left = i == 0 ? axis : Unit(p - centers[i - 1], axis);
                var right = i + 1 == n ? left : Unit(centers[i + 1] - p, left);
                var t = Unit(left + right, right);
                // Parallel transport keeps a tube from twisting when it crosses
                // the vertical. The first frame alone needs a reference axis.
                var sum = axis + t;
                if (sum.LengthSquared() > 1e-8f) u -= 2 * Vector3.Dot(u, sum) / sum.LengthSquared() * sum;
                axis = t;
                u = Unit(u - Vector3.Dot(u, t) * t, Side(t));
                if (i > 0 && i + 1 < n)
                    slope = (radii[i + 1] - radii[i - 1]) /
                        (Vector3.Distance(p, centers[i - 1]) + Vector3.Distance(p, centers[i + 1]));
                else
                {
                    // This ring is shared with the round cap. Bisect its
                    // radial normal and the slope of the adjacent taper.
                    int j = i == 0 ? 1 : i - 1;
                    float dr = i == 0 ? radii[j] - r : r - radii[j];
                    float ds = Vector3.Distance(p, centers[j]);
                    slope = dr / (ds + MathF.Sqrt(ds * ds + dr * dr));
                }
            }
            Ring(p, axis, u, r, slope, true, r);
        }
        for (int j = 1; j < cap; j++)
        {
            float a = j * MathF.PI / (2 * cap);
            Ring(p + r * MathF.Sin(a) * axis, axis, u, r * MathF.Cos(a), -MathF.Tan(a), true, r);
        }
        int tip = Vertices, m = circle.Length, last = tip - m;
        Vertex(p + r * axis, axis, u, r);
        for (int j = 0; j < m; j++) Face(last + j, last + (j + 1) % m, tip);
    }
}
