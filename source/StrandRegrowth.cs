using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Detached material stays in the source solver and keeps its age. The first
// edge is open, so a branch never connects to an unrelated packet in the list.
internal static class StrandRegrowth
{
    // Measure the change in gap between the two supports before the drop
    // slides. Shift the baseline by the slide so it cannot add up over time.
    internal static bool Opened(ref float closest, float beforeSlide, float afterSlide, float separation)
    {
        float opening = beforeSlide - closest;
        // The sum of two rounded metre values can exceed the rounded
        // measured gap by one float step, even at exactly 3 + 2 = 5 mm.
        if (opening > 0 && MathF.BitIncrement(beforeSlide) >= closest + separation) return true;
        closest = MathF.Max(0, afterSlide - MathF.Max(0, opening));
        return false;
    }

    internal static N3 Slide(N3 gravity, N3 acceleration, float inertia, float speed)
    {
        float gravityScale = gravity.Length();
        return (gravity - inertia * acceleration) * (speed / (gravityScale > 0 ? gravityScale : 4.9f));
    }

    internal static N3 SurfaceVelocity(N3 drive, N3 pull, N3 normal, bool flowing)
    {
        drive -= normal * N3.Dot(normal, drive);
        pull -= normal * N3.Dot(normal, pull);
        // A trailing bead can stretch a link but must not stop the next
        // one. Keep sideways and downhill tension and normal break physics.
        float along = N3.Dot(pull, drive);
        if (flowing && along < 0 && drive.LengthSquared() > 0)
            pull -= drive * (along / drive.LengthSquared());
        return drive + pull;
    }

    internal static N3 Outward(N3 force, N3 normal) =>
        force - normal * MathF.Min(0, N3.Dot(force, normal));

    internal static bool Shedding(StrandPoint p, float threshold, float inertia, ref bool latched)
    {
        if (threshold <= 0 || inertia <= 0) return latched = false;
        float force = Outward(-p.AnchorAcceleration, p.Normal).LengthSquared();
        if (force < threshold * threshold * .25f) latched = false;
        return !latched && force >= threshold * threshold;
    }

    internal static bool CanSplit(StrandPoint donor, float fraction, float density) =>
        donor.Pinned && !donor.RootPinned && !donor.Secondary && donor.Visible &&
        // Below the solver's inverse-mass floor a subdivision adds effective mass.
        donor.Volume * fraction * density >= 3 * .0001f;

    internal static void Split(StrandSolver solver, StrandPoint donor, float fraction, float length,
        N3? other, N3 otherNormal)
    {
        var settings = solver.Settings;
        float taken = donor.Volume * fraction;
        donor.Volume -= taken;
        float rest = length * .5f;
        var force = Outward(settings.Gravity - settings.Inertia * donor.AnchorAcceleration, donor.Normal);
        float magnitude = force.Length();
        // The free end starts close to the skin. Give it enough normal
        // clearance to fall past the donor during the reattachment delay.
        var direction = magnitude > 0 ? force / magnitude : donor.Normal;
        var tip = other ?? donor.Position + (direction + donor.Normal) * MathF.Min(.002f, rest * .5f);
        var velocity = other.HasValue ? default :
            (direction + donor.Normal * .45f) * MathF.Sqrt(magnitude * rest);
        for (int i = 0; i < 3; i++)
        {
            var at = N3.Lerp(donor.Position, tip, i * .5f);
            var p = new StrandPoint
            {
                Secondary = true, Volume = taken / 3, Age = donor.Age, LastSupported = donor.Age,
                Supported = true, Fade = donor.Fade, Coordinate = donor.Coordinate + rest * i,
                RestLength = rest, BreakBefore = i == 0, Position = at, Previous = at,
                ReattachTime = settings.ReattachDelay, Velocity = velocity * (i * .5f)
            };
            if (i == 0) p.Pin(at, donor.Normal);
            if (i == 2 && other.HasValue) p.Pin(at, otherNormal);
            if (!other.HasValue || i == 0) p.CopyMotionFrom(donor);
            solver.Points.Add(p);
        }
    }
}
