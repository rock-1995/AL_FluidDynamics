using N3 = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;

namespace AL_FluidDynamics;

internal static class StrandMotion
{
    // AL can place actors directly without sending a move event.
    // A displacement of over 25 cm at over 10 m/s is treated as placement.
    internal static bool Jumped(N3 delta, float dt)
    {
        float jump = MathF.Max(.25f, 10 * MathF.Min(dt, .1f));
        return delta.LengthSquared() > jump * jump;
    }

    // Sampled once per actor. Root motion excludes local animation of the
    // limbs, so a placement can be recognised even near the axis of a turn.
    internal static bool RootJumped(N3 delta, NQ turn, float dt)
    {
        float distance = MathF.Max(.15f, 4 * MathF.Min(dt, .1f));
        return delta.LengthSquared() > distance * distance || MathF.Abs(turn.W) < .9238795f; // 45 degrees
    }

    // AL can place the cast on successive frames, then change pose or swap
    // the skin. Wait one actor discovery interval after the last discontinuity.
    // A missing anchor keeps its binding, but cannot keep renewing the
    // placement timer on the visible side of another support.
    internal static void Prepare(List<StrandPoint> points, float dt)
    {
        for (int first = 0, end; first < points.Count; first = end)
        {
            bool supported = StrandSolver.SupportedPiece(points, first, out end);
            float remaining = 0;
            bool seenPin = false;
            for (int i = first; i < end; i++)
            {
                var p = points[i];
                // A nozzle can release, or a mesh disappear, while the
                // two supports are in different world frames.
                if (p.Gap && (!p.Pinned || !seenPin))
                    CloseReleasedGap(points, first, i, end);
                seenPin |= p.Pinned;
                if (!p.Visible) continue;
                remaining = MathF.Max(remaining, p.PlacementTime - dt);
                if (p.Pinned && (p.Placed || Jumped(p.AnchorDelta, dt)))
                    remaining = .25f;
            }
            if (!supported) continue;
            for (int i = first; i < end; i++)
            {
                var p = points[i];
                p.Placed = false;
                p.PlacementTime = p.Visible ? remaining : .25f;
                if (!p.Placing) continue;
                p.ResetMotion();
                p.Velocity = default;
                p.StrainTime = 0;
                p.Stretch = 1;
            }
        }
    }

    private static void CloseReleasedGap(List<StrandPoint> points, int first, int index, int end)
    {
        var p = points[index];
        p.Gap = false;
        if (p.Pinned)
        {
            // The first support released. Transfer its loose prefix to the
            // frame of the surviving pin, preserving the original offsets.
            for (int i = first; i < index; i++)
                points[i].Previous = points[i].Position += p.GapOffset;
        }
        else
        {
            // The far support released. Fold the point back onto the near
            // side and pass the discontinuity along to the next support.
            p.Previous = p.Position -= p.GapOffset;
            if (index + 1 == end) return;
            var next = points[index + 1];
            next.GapOffset = p.GapOffset + (next.Gap ? next.GapOffset : default);
            next.Gap = true;
        }
    }

    // Measure the actual surface before sliding the contact on it. Otherwise
    // its own slide would be fed back as character acceleration on every frame.
    internal static bool SampleAnchor(StrandPoint p, N3 delta, float dt, bool resetMotion, StrandSettings settings)
    {
        bool reset = resetMotion || dt <= 0 || Jumped(delta, dt);
        if (reset || settings.Inertia == 0)
        {
            p.ResetMotion();
            p.MotionReset = reset;
            return reset;
        }
        var velocity = delta / dt;
        if (p.HasMotion)
        {
            float blend = settings.MotionSmoothing > 0 ? 1 - MathF.Exp(-dt / settings.MotionSmoothing) : 1;
            var change = (velocity - p.AnchorVelocity) * blend;
            p.AnchorAcceleration = change / dt;
            p.AnchorVelocity += change;
        }
        else
        {
            p.AnchorVelocity = velocity;
            p.AnchorAcceleration = default;
            p.HasMotion = true;
        }
        p.MotionReset = false;
        return false;
    }

    // Translate the strand before collision sweeps. Its free points solve
    // relative to the moving support, with the opposite acceleration.
    internal static void Follow(List<StrandPoint> points, bool resetMotion, StrandSettings settings = null)
    {
        bool inertia = settings != null && settings.Inertia > 0;
        for (int first = 0, end; first < points.Count; first = end)
        {
            if (!StrandSolver.SupportedPiece(points, first, out end))
            {
                // A nozzle alone does not drag the airborne portion of a jet.
                for (int i = first; i < end; i++)
                {
                    if (!points[i].Pinned) points[i].Visible = true;
                    points[i].LeaveFrame();
                }
                continue;
            }
            int left = -1;
            float span = 0;
            for (int i = first; i < end; i++)
            {
                var point = points[i];
                if (left >= 0) span += point.RestLength;
                if (!point.Pinned) continue;
                bool reset = resetMotion || point.Placing;
                if (reset) point.ResetMotion();
                if (left < 0)
                {
                    point.Gap = false;
                    for (int j = first; j < i; j++)
                        CarryEnd(points[j], point, reset, inertia);
                }
                else
                {
                    float distance = 0;
                    var a = points[left];
                    bool placing = a.Placing || point.Placing;
                    bool visible = a.Visible && point.Visible;
                    // While one end is in transit keep the middle with the
                    // first support. Exclude the temporary offset from the old
                    // chord so the peer's eventual move isn't applied twice.
                    var chord = point.Position - a.Position;
                    var old = chord - (point.AnchorDelta - a.AnchorDelta);
                    if (point.Gap) old -= point.GapOffset;
                    bool apart = false;
                    if (placing || point.Gap)
                    {
                        float limit = span * settings.BreakStretchRatio;
                        apart = chord.LengthSquared() > limit * limit &&
                            (point.Gap || chord.Length() > old.Length() + span);
                        point.Gap = placing && apart;
                        if (point.Gap) point.GapOffset = chord - N3.Transform(old, a.AnchorTurn);
                        else if (apart) point.BreakBefore = true;
                    }
                    for (int j = left + 1; j < i; j++)
                    {
                        if (apart)
                        {
                            CarryEnd(points[j], a, true, inertia);
                            // This is still a bridge. Keep its saved shape for
                            // reunion without drawing a frozen half-strand.
                            points[j].Visible = visible;
                            continue;
                        }
                        distance += points[j].RestLength;
                        float t = span > 0 ? distance / span : (float)(j - left) / (i - left);
                        var shift = placing ? a.AnchorDelta + (chord - old) * t :
                            N3.Lerp(a.AnchorDelta, point.AnchorDelta, t);
                        if (placing)
                        {
                            var offset = points[j].Position - (a.Position - a.AnchorDelta + old * t);
                            shift += N3.Transform(offset, NQ.Slerp(a.AnchorTurn, point.AnchorTurn, t)) - offset;
                        }
                        var speed = N3.Lerp(a.AnchorVelocity, point.AnchorVelocity, t);
                        Carry(points[j], shift, speed, visible, resetMotion || placing, inertia);
                    }
                }
                left = i;
                span = 0;
            }
            var last = points[left];
            for (int j = left + 1; j < end; j++)
                CarryEnd(points[j], last, resetMotion || last.Placing, inertia);
        }
    }

    private static void CarryEnd(StrandPoint p, StrandPoint pin, bool reset, bool inertia)
    {
        var shift = pin.AnchorDelta;
        if (pin.Placing)
        {
            var offset = p.Position - (pin.Position - shift);
            shift += N3.Transform(offset, pin.AnchorTurn) - offset;
        }
        Carry(p, shift, pin.AnchorVelocity, pin.Visible, reset, inertia);
    }

    private static void Carry(StrandPoint p, N3 move, N3 velocity, bool visible, bool reset, bool inertia)
    {
        p.Visible = visible;
        p.Position += move;
        p.Previous = reset ? p.Position : p.Previous + move;
        if (reset || !visible || !inertia)
        {
            if (reset || !visible) p.Velocity = default;
            p.ResetMotion();
            return;
        }
        // Difference from the last simulated frame, even when multiple
        // render callbacks precede a single fixed physics step.
        if (!p.HasMotion) p.AnchorVelocity = velocity;
        p.PendingDeltaV = velocity - p.AnchorVelocity;
        p.HasMotion = true;
        p.MotionReset = false;
    }

    // Reclassify after solving: a contact or a break can happen on the last
    // substep of this frame. Hanging tips share the life of their support.
    internal static void Classify(List<StrandPoint> points)
    {
        for (int first = 0, end; first < points.Count; first = end)
        {
            bool bound = StrandSolver.SupportedPiece(points, first, out end);
            for (int i = first; i < end; i++)
            {
                var p = points[i];
                p.Supported = bound;
                if (bound) p.LastSupported = p.Age;
            }
        }
    }
}
