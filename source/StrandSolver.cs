using System;
using System.Collections.Generic;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Distances in metres, time in seconds. Keeping volume in cm³ also keeps the
// mass scale used by the compliance and the inverse-mass floor unchanged.
internal sealed class StrandSettings
{
    internal float FlowRate = 4f, EmissionDuration = .15f, EmissionInterval = .025f;
    internal float ResidueFraction = .08f, Density = 1f, Compliance = .01f;
    internal float Viscosity = 14f, AirDrag = .6f, VolumeRedistributionRate = .8f;
    // Two centimetres per unit, including viscosity assigned by a face emitter.
    internal float MaxStrandLength => Viscosity / 50f;
    internal float Inertia = .35f, MotionSmoothing = .05f, SwingDamping = 1.5f;
    internal float BreakStretchRatio = 1.5f, BreakDelay = 3f, MaxRadius = .03f;
    internal float RootReleaseDelay = 5f, ReattachDelay = .1f;
    internal bool FreeJet, Residual;
    internal float FixedSimulationDelta = 1f / 60f;
    internal int MaxPoints = 32, ConstraintIterations = 2, MaxSimulationSubsteps = 4;
    internal N3 Gravity = new(0, -4.9f, 0);
}

internal sealed class StrandPoint
{
    internal N3 Position, Previous, Velocity, Normal;
    internal float Volume, Radius, RestLength, Coordinate, Age, Stretch = 1, StrainTime, ReattachTime;
    internal bool Pinned, RootPinned, BreakBefore, Fresh, Visible = true;
    internal float Fade = 1f;
    internal bool Supported, Secondary;
    internal float HangingTime;
    internal float WashDuration = -1, WashLeft, WashSpeed;
    internal bool Rinsed => WashDuration >= 0;
    // A previous deposit can be held by a different solver or by the water
    // gun. Numeric keys never keep a washed or recycled drop alive.
    internal long TrailTag, TrailFrom;
    internal void ClearTrail() => TrailTag = TrailFrom = 0;
    internal bool Follows(StrandPoint other) => TrailTag != 0 && other.TrailTag != 0 &&
        (TrailFrom == other.TrailTag || other.TrailFrom == TrailTag);
    internal static bool FilmReaches(float ra, float rb, float distanceSquared)
    {
        // A deposited neck can stretch one more small diameter before it
        // dries into separate beads. Never use this reach to start a pool.
        float reach = ra + rb + 3 * MathF.Min(ra, rb);
        return distanceSquared < reach * reach;
    }
    // One smaller radius of clear space can be spanned by a short neck.
    // Physics uses unscaled radii, rendering uses the visible radii.
    internal static bool WithinTrail(float ra, float rb, float distanceSquared)
    {
        float reach = ra + rb + MathF.Min(ra, rb);
        return distanceSquared <= reach * reach;
    }
    internal static bool WithinTrail(StrandPoint a, StrandPoint b, float distanceSquared) =>
        WithinTrail(a.Radius * a.Fade, b.Radius * b.Fade, distanceSquared);
    internal float LastSupported;
    // On a support the velocity is sampled from the skin. On a hanging point
    // it is the velocity of the frame in which Velocity is integrated.
    internal N3 AnchorDelta, AnchorVelocity, AnchorAcceleration, PendingDeltaV;
    internal System.Numerics.Quaternion AnchorTurn = System.Numerics.Quaternion.Identity;
    // A gap is a temporary rendering boundary, never a topology change.
    internal bool Placed, Gap;
    internal float PlacementTime;
    internal bool Placing => PlacementTime > 0;
    internal N3 GapOffset;
    internal bool HasMotion, MotionReset;
    internal float Lambda, Weight;

    internal void ResetMotion()
    {
        AnchorVelocity = AnchorAcceleration = PendingDeltaV = default;
        HasMotion = false;
        MotionReset = true;
    }

    internal void CopyMotionFrom(StrandPoint support)
    {
        AnchorVelocity = support.AnchorVelocity;
        AnchorAcceleration = support.AnchorAcceleration;
        HasMotion = support.HasMotion;
        MotionReset = support.MotionReset;
    }

    internal void LeaveFrame()
    {
        PlacementTime = 0;
        Gap = false;
        if (Pinned || !HasMotion) return;
        Velocity += AnchorVelocity;
        ResetMotion();
    }

    internal void Pin(N3 position, N3 normal)
    {
        if (!Pinned) ResetMotion();
        Fresh = false;
        Pinned = true;
        Position = Previous = position;
        Normal = normal;
        Velocity = N3.Zero;
        ReattachTime = 0;
    }

    internal void Unpin(float cooldown = 0)
    {
        // Keep relative velocity while another support holds the strand.
        // LeaveFrame adds the old support velocity only after the last release.
        Fresh = Pinned = RootPinned = false;
        ClearTrail();
        Normal = N3.Zero;
        Previous = Position;
        ReattachTime = cooldown;
    }
}

internal sealed class StrandSolver
{
    internal readonly StrandSettings Settings;
    // Stable objects for surface bindings. New fluid enters immediately after
    // the root. A broken edge starts a new independent strand in the same list.
    internal readonly List<StrandPoint> Points;
    internal float Age { get; private set; }
    internal float EmittedVolume { get; private set; }
    internal Action<int> OnEmit;
    private int emitted;
    internal bool Emitting { get; private set; }
    internal bool RootPinned => Points[0].RootPinned;
    internal bool MouthSource;
    internal bool SurfaceLeak => Settings.Residual && !MouthSource;

    // Integrate applies gravity before exponential drag. Sum that same
    // recurrence over the flight time, including the first gravity step.
    // The minimum-energy arc bounds compensation for very low speeds.
    internal static N3 AimVelocity(StrandSettings settings, N3 offset, float speed)
    {
        double d = offset.Length(), g = settings.Gravity.Length();
        if (d == 0 || speed <= 0) return N3.Zero;
        double t = d / speed;
        if (g > 0) t = Math.Min(t, Math.Sqrt(2 * d / g));
        double h = settings.FixedSimulationDelta, k = settings.AirDrag;
        double velocityTerm = t, gravityTerm = .5 * t * (t + h);
        if (k > 1e-6)
        {
            double step = h / (Math.Exp(k * h) - 1);
            velocityTerm = step * (1 - Math.Exp(-k * t));
            gravityTerm = step * (t - velocityTerm);
        }
        return (offset - settings.Gravity * (float)gravityTerm) / (float)velocityTerm;
    }

    private N3 launch;
    private float accumulator, sinceStop;
    private bool trimmed;
    // Keep fractional packets in double precision. Nine 60 Hz float steps
    // otherwise leave a phantom seventh packet after a 150 ms emission.
    private double remaining, pending;
    private int sourceCount = 1;

    internal StrandSolver(StrandSettings settings, N3 root, N3 velocity)
    {
        Settings = settings;
        launch = velocity;
        remaining = settings.EmissionDuration;
        Emitting = remaining > 0;
        Points = new List<StrandPoint>(Math.Min(256, settings.MaxPoints))
        {
            new() { Position = root, Previous = root, Pinned = true, RootPinned = true }
        };
    }

    internal void StopEmission()
    {
        if (!Emitting) return;
        if (pending > 1e-8) Emit((float)pending);
        pending = remaining = 0;
        Emitting = false;
        if (Settings.FreeJet) RemoveDrop(0);
    }

    internal void ReleaseRoot()
    {
        if (!RootPinned) return;
        StopEmission();
        if (Settings.FreeJet) return;
        var root = Points[0];
        // The mouth root is still inside the character when it lets go.
        // Its first step must be able to land on the tongue or inner lip.
        root.Unpin(MouthSource ? 0 : Settings.ReattachDelay);
        if (root.HasMotion && !SupportedPiece(Points, 0, out _)) root.LeaveFrame();
    }

    // Removing a drop must cut its incident edges, never splice the two
    // adjacent pieces into a new strand. The emitter retains its root slot.
    internal void RemoveDrop(int i)
    {
        trimmed = true;
        if (i + 1 < Points.Count) Points[i + 1].BreakBefore = true;
        if (i < sourceCount) sourceCount = Math.Max(1, i);
        if (i > 0) Points.RemoveAt(i);
        else
        {
            var root = Points[0];
            root.Volume = root.Radius = 0;
            root.Visible = false;
            if (!Emitting) { root.RootPinned = false; root.Pinned = true; }
        }
    }

    internal void Advance(float dt, N3 root, N3 velocity, Action<StrandPoint, float> onFreeStep = null)
    {
        if (trimmed)
        {
            ReleaseUnsupported();
            trimmed = false;
        }
        float h = Settings.FixedSimulationDelta;
        launch = velocity;
        if (RootPinned) Points[0].Position = root;
        accumulator += MathF.Min(dt, .1f);
        int steps = 0;
        while (accumulator >= h && steps < Settings.MaxSimulationSubsteps)
        {
            accumulator -= h;
            steps++;
        }
        for (int remainingSteps = steps; remainingSteps > 0; remainingSteps--)
        {
            Age += h;
            if (Emitting) Feed(h);
            else if (RootPinned && Settings.RootReleaseDelay > 0)
            {
                sinceStop += h;
                if (sinceStop >= Settings.RootReleaseDelay) ReleaseRoot();
            }
            Integrate(h, remainingSteps);
            SolveLengths(h);
            UpdateVolumes(h);
            if (BreakEdges(h)) ReleaseUnsupported();
            UpdateRadii();
            // Fresh points can hit other surfaces straight away. The contact
            // handler ignores only the source during the initial cooldown.
            if (onFreeStep != null)
                foreach (var p in Points)
                    if (!p.Pinned && !p.Placing && (p.ReattachTime <= 0 || p.Fresh)) onFreeStep(p, h);
            LimitLength();
            if (SurfaceLeak && Points.Count > 1) DrainTails(h);
        }
        // Moving anchors and new contact strands can change on a render-only frame.
        if (steps == 0) LimitLength();
        if (steps == Settings.MaxSimulationSubsteps) accumulator = MathF.Min(accumulator, h);
    }

    internal static bool SupportedPiece(List<StrandPoint> points, int first, out int end)
    {
        bool supported = false;
        end = first;
        do
        {
            var p = points[end++];
            supported |= p.Pinned && !p.RootPinned && p.Volume > 0;
        }
        while (end < points.Count && !points[end].BreakBefore);
        return supported;
    }

    // Breaks and quota removals may cut the last support before another
    // render callback. Convert relative velocity to world velocity once.
    internal void ReleaseUnsupported()
    {
        for (int first = 0, end; first < Points.Count; first = end)
            if (!SupportedPiece(Points, first, out end))
                for (int i = first; i < end; i++) Points[i].LeaveFrame();
    }

    private void Feed(float h)
    {
        float interval = Settings.EmissionInterval;
        double time = Math.Min(h, remaining);
        remaining -= time;
        pending += time;
        while (pending >= interval - Math.Min(1e-8, interval * 1e-6))
        {
            if (!Emit(interval))
            {
                pending = 0;
                StopEmission();
                return;
            }
            pending -= interval;
        }
        if (remaining <= 1e-8f) StopEmission();
    }

    // The camera is not a physical anchor. A camera cut must not reconnect
    // an old packet across the scene, even for one frame before BreakEdges.
    internal bool JetReaches(N3 origin)
    {
        if (sourceCount <= 1) return false;
        var first = Points[1];
        float interval = MathF.Max(Settings.FixedSimulationDelta, Settings.EmissionInterval);
        float reach = MathF.Max(first.RestLength, launch.Length() * interval)
            * MathF.Max(1, Settings.BreakStretchRatio);
        return N3.DistanceSquared(first.Position, origin) <= reach * reach;
    }

    private bool Emit(float seconds)
    {
        float volume = Settings.FlowRate * seconds;
        if (sourceCount >= Settings.MaxPoints || volume <= 0) return false;
        var root = Points[0];
        float residue = volume * Math.Clamp(Settings.ResidueFraction, 0, 1);
        float speed = launch.Length();
        float rest = MathF.Max(.001f, speed * seconds);
        N3 origin = root.Position;
        if (speed > 0) origin += launch * (MathF.Min(rest, .01f) * .25f / speed);
        root.Volume += residue;
        root.Coordinate += rest;
        // An aimed jet has no physical attachment to the camera. Connect
        // successive packets to each other, keeping the source edge open.
        if (Settings.FreeJet && JetReaches(origin)) Points[1].BreakBefore = false;
        Points.Insert(1, new StrandPoint
        {
            BreakBefore = Settings.FreeJet,
            Position = origin, Previous = origin, Velocity = launch, Volume = volume - residue,
            RestLength = rest, Coordinate = root.Coordinate,
            Fresh = true, ReattachTime = MathF.Max(.05f, Settings.ReattachDelay)
        });
        sourceCount++;
        EmittedVolume += volume;
        OnEmit?.Invoke(emitted++);
        return true;
    }

    private void Integrate(float h, int remainingSteps)
    {
        float density = Settings.Density;
        float viscous = 1 - MathF.Exp(-MathF.Max(0, Settings.Viscosity) * h);
        float drag = MathF.Exp(-MathF.Max(0, Settings.AirDrag) * h);
        float swingDrag = drag * MathF.Exp(-Settings.SwingDamping * h);
        foreach (var p in Points)
        {
            p.Weight = p.Pinned || !p.Visible || p.Placing ? 0 : 1 / MathF.Max(.0001f, density * p.Volume);
            p.Lambda = 0;
            p.Age += h;
            p.ReattachTime = MathF.Max(0, p.ReattachTime - h);
            if (!p.Pinned && p.HasMotion)
            {
                // Distribute the measured velocity change over this frame's
                // fixed steps. A render frame without a step consumes none.
                var change = p.PendingDeltaV / remainingSteps;
                p.PendingDeltaV -= change;
                p.AnchorVelocity += change;
                p.Velocity -= change * Settings.Inertia;
            }
        }
        // Damp relative motion along the strand, preserving lateral motion.
        for (int i = 1; i < Points.Count; i++)
        {
            var a = Points[i - 1];
            var b = Points[i];
            float w = a.Weight + b.Weight;
            if (b.BreakBefore || b.Gap || w == 0) continue;
            N3 d = b.Position - a.Position;
            float d2 = d.LengthSquared();
            if (d2 < 1e-12f) continue;
            N3 impulse = d * (N3.Dot(b.Velocity - a.Velocity, d) * viscous / (w * d2));
            a.Velocity += impulse * a.Weight;
            b.Velocity -= impulse * b.Weight;
        }
        foreach (var p in Points)
        {
            p.Previous = p.Position;
            if (p.Weight == 0) continue;
            p.Velocity = (p.Velocity + Settings.Gravity * h) * (p.HasMotion ? swingDrag : drag);
            p.Position += p.Velocity * h;
        }
        for (int i = 1; i < Points.Count; i++)
        {
            var p = Points[i];
            p.Stretch = p.BreakBefore || p.Placing || !Points[i - 1].Visible ? 1 :
                N3.Distance(p.Position, Points[i - 1].Position) / p.RestLength;
        }
    }

    private void SolveLengths(float h)
    {
        float alpha = MathF.Max(0, Settings.Compliance) / (h * h);
        for (int iteration = 0; iteration < Settings.ConstraintIterations; iteration++)
        for (int i = 1; i < Points.Count; i++)
        {
            var a = Points[i - 1];
            var b = Points[i];
            float w = a.Weight + b.Weight;
            if (b.BreakBefore || b.Gap || w == 0) continue;
            N3 d = b.Position - a.Position;
            float length = d.Length();
            float error = length - b.RestLength;
            if (length == 0 || (error <= 0 && b.Lambda == 0)) continue;
            // Unilateral XPBD: a slack strand cannot push its ends apart.
            float lambda = MathF.Min(0, b.Lambda - (error + alpha * b.Lambda) / (w + alpha));
            N3 delta = d * ((lambda - b.Lambda) / length);
            b.Lambda = lambda;
            a.Position -= delta * a.Weight;
            b.Position += delta * b.Weight;
        }
        foreach (var p in Points)
            if (p.Weight > 0) p.Velocity = (p.Position - p.Previous) / h;
    }

    private float Span(int i)
    {
        var p = Points[i];
        // A hidden contact may still be at the old location. Its distance
        // must not thin the visible strand or draw volume across the gap.
        float left = i > 0 && !p.BreakBefore && !p.Gap && Points[i - 1].Visible
            ? N3.Distance(p.Position, Points[i - 1].Position) : 0;
        float right = i + 1 < Points.Count && !Points[i + 1].BreakBefore && !Points[i + 1].Gap && Points[i + 1].Visible
            ? N3.Distance(p.Position, Points[i + 1].Position) : 0;
        return MathF.Max(.0005f, .5f * (left + right));
    }

    private void UpdateVolumes(float h)
    {
        float rate = 1 - MathF.Exp(-MathF.Max(0, Settings.VolumeRedistributionRate) * h);
        for (int i = 1; i < Points.Count; i++)
        {
            var a = Points[i - 1];
            var b = Points[i];
            if (b.BreakBefore || a.RootPinned || b.RootPinned || a.Placing || b.Placing || !a.Visible || !b.Visible) continue;
            float sa = Span(i - 1), sb = Span(i);
            float transfer = rate * (a.Volume * sb - b.Volume * sa) / (sa + sb);
            transfer = Math.Clamp(transfer, -.25f * b.Volume, .25f * a.Volume);
            a.Volume -= transfer;
            b.Volume += transfer;
        }
    }

    internal void Cut(int index)
    {
        var point = Points[index];
        point.BreakBefore = true;
        point.Stretch = 1;
        point.StrainTime = 0;
        sourceCount = Math.Min(sourceCount, index);
    }

    internal void SeparateAt(int index)
    {
        Cut(index);
        ReleaseUnsupported();
        UpdateRadii();
    }

    // A short, one-ended thread can hang at equilibrium without ever
    // exceeding its stretch ratio. Time the neck only while the free run
    // actually ends in air. A span between two supports is a bridge.
    private void DrainTails(float h)
    {
        bool broken = false;
        for (int first = 0, end; first < Points.Count; first = end)
        {
            int left = -1, right = -1;
            bool settled = true;
            end = first;
            do
            {
                var p = Points[end];
                if (!p.Visible || p.Gap || p.Placing) settled = false;
                if (p.Pinned)
                {
                    if (left < 0) left = end;
                    right = end;
                }
                end++;
            }
            while (end < Points.Count && !Points[end].BreakBefore);
            var a = Points[first];
            var b = Points[end - 1];
            if (settled && left > first && !Points[left].RootPinned)
                broken |= DrainNeck(a, left, h);
            else a.HangingTime = 0;
            if (settled && right >= first && right < end - 1 && !Points[right].RootPinned)
                broken |= DrainNeck(b, right + 1, h);
            else b.HangingTime = 0;
        }
        if (!broken) return;
        ReleaseUnsupported();
        UpdateRadii();
    }

    private bool DrainNeck(StrandPoint tip, int edge, float h)
    {
        tip.HangingTime += h;
        if (tip.HangingTime < Settings.BreakDelay) return false;
        tip.HangingTime = 0;
        Cut(edge);
        return true;
    }

    // Measure the settled polyline after collisions. A cut leaves all particles
    // on their own side of the gap and starts a fresh length budget at its tip.
    private void LimitLength()
    {
        float limit = Settings.MaxStrandLength, length = 0;
        bool broken = false;
        for (int i = 1; i < Points.Count; i++)
        {
            var a = Points[i - 1];
            var b = Points[i];
            if (b.BreakBefore || b.Gap || a.Placing || b.Placing || !a.Visible || !b.Visible)
            {
                length = 0;
                continue;
            }
            length += N3.Distance(a.Position, b.Position);
            if (length <= limit && limit > 0) continue;
            Cut(i);
            broken = true;
            length = 0;
        }
        if (!broken) return;
        ReleaseUnsupported();
        UpdateRadii();
    }

    private bool BreakEdges(float h)
    {
        bool broken = false;
        float threshold = MathF.Max(1, Settings.BreakStretchRatio);
        for (int i = 1; i < Points.Count; i++)
        {
            var p = Points[i];
            if (p.BreakBefore || p.Placing || Points[i - 1].Placing || !p.Visible || !Points[i - 1].Visible) continue;
            float finalStretch = N3.Distance(Points[i - 1].Position, p.Position) / p.RestLength;
            if (MathF.Max(p.Stretch, finalStretch) <= threshold)
            {
                p.StrainTime = 0;
                continue;
            }
            p.StrainTime += h;
            if (p.StrainTime < Settings.BreakDelay) continue;
            Cut(i);
            broken = true;
            // The new piece starts with cleared strain timers. Keep its
            // volume, velocity, surface bindings and visual coordinates.
            while (i + 1 < Points.Count && !Points[i + 1].BreakBefore) Points[++i].StrainTime = 0;
        }
        return broken;
    }

    private void UpdateRadii()
    {
        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            float v = p.Volume * 1e-6f;
            float sphere = MathF.Cbrt(3 * v / (4 * MathF.PI));
            float tube = MathF.Sqrt(v / (MathF.PI * Span(i)));
            p.Radius = MathF.Min(Settings.MaxRadius, MathF.Min(sphere, tube));
        }
    }
}
