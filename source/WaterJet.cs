using System;
using System.Collections.Generic;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Uses the plugin's metre-scale particles and D geometry. The water path
// integrates each particle independently: no viscosity, springs or regrowth.
internal sealed class WaterJet
{
    internal struct Options
    {
        internal float Speed, Rate, Radius, Gravity, FlightLife, SlideSpeed, SurfaceLife;
        internal int Capacity;
    }

    internal interface ISurface
    {
        object SurfaceKey => this;
        bool Retained => false;
        // Update the contact from this frame's posed triangle and project
        // gravity onto it. False means the surface no longer exists.
        bool Slide(float distance, ref N3 position, ref N3 normal);
    }

    internal delegate ISurface Trace(StrandPoint point, out float fraction);
    private sealed class Drop
    {
        internal readonly StrandPoint Point = new();
        internal ISurface Surface;
        internal float TimeOnSurface;
        internal int Stream;
    }

    private readonly List<Drop> drops = new();
    internal IEnumerable<(StrandPoint Point, ISurface Surface)> Attached()
    {
        foreach (var drop in drops)
            if (drop.Surface != null) yield return (drop.Point, drop.Surface);
    }
    private readonly Stack<Drop> reserve = new();
    private readonly StrandPoint nozzle = new();
    private readonly Trace trace;
    private double fraction, travel;
    private N3 lastOrigin, lastDirection;
    private bool firing;
    private int stream;
    internal readonly List<StrandPoint> Draw = new();
    internal int Count => drops.Count;
    internal WaterJet(Trace trace) => this.trace = trace;

    internal static StrandStyle Style(int sides, float variation) => new()
    {
        Width = 1, Tip = 1, Anchor = 1, Sides = sides, Samples = 2,
        Variation = variation, Wavelength = .01f, NoiseMin = .055f, NoiseMax = .055f
    };

    private Drop Spawn(N3 origin, N3 velocity, float radius)
    {
        var drop = reserve.Count == 0 ? new Drop() : reserve.Pop();
        var p = drop.Point;
        p.ClearTrail();
        p.Position = p.Previous = origin;
        p.Velocity = velocity;
        p.Radius = radius;
        p.Coordinate = (float)travel;
        p.Volume = 4f / 3 * MathF.PI * radius * radius * radius * 1e6f;
        p.Pinned = false;
        p.Fresh = true;
        p.Fade = 1;
        p.Age = 0;
        p.Normal = default;
        drop.TimeOnSurface = 0;
        drop.Stream = stream;
        return drop;
    }

    private void Recycle(Drop drop)
    {
        drop.Surface = null;
        reserve.Push(drop);
    }

    private static bool SameSide(Drop a, Drop b) =>
        a.Surface != null && b.Surface != null &&
        ReferenceEquals(a.Surface.SurfaceKey, b.Surface.SurfaceKey) &&
        N3.Dot(a.Point.Normal, b.Point.Normal) > 0;

    private bool Advance(Drop drop, float dt, in Options settings, ref Drop lastContact)
    {
        var p = drop.Point;
        p.Age += dt;
        if (drop.Surface != null)
        {
            drop.TimeOnSurface += dt;
            if (drop.TimeOnSurface >= settings.SurfaceLife) return false;
            p.Previous = p.Position;
            if (!drop.Surface.Slide(settings.SlideSpeed * dt, ref p.Position, ref p.Normal)) return false;
            p.Fade = MathF.Min(1, (settings.SurfaceLife - drop.TimeOnSurface) * 5 / settings.SurfaceLife);
            // At the underside of an overhang the drop falls free. This is
            // runoff, so it cannot produce a second native hit or a new trail.
            if (settings.SlideSpeed > 0 && p.Normal.Y < -.7f)
            {
                drop.Surface = null;
                p.Unpin();
                p.Velocity = -N3.UnitY * settings.SlideSpeed;
            }
            // A stationary trail bead under the jet must not absorb every
            // future hit at the same spot. Moving packets still share volume.
            else if (!drop.Surface.Retained) lastContact = drop;
            return true;
        }
        if (p.Age - drop.TimeOnSurface > settings.FlightLife) return false;
        p.Previous = p.Position;
        p.Position += p.Velocity * dt - .5f * settings.Gravity * dt * dt * N3.UnitY;
        p.Velocity.Y -= settings.Gravity * dt;
        if (!p.Fresh || dt <= 0) return true;
        drop.Surface = trace(p, out float impact);
        if (drop.Surface == null) return true;
        if (settings.SurfaceLife <= 0) return false;
        // A sweep may land early in this frame. Move the new bead for the
        // remaining fraction so a moving aim leaves a smooth track even at 30 Hz.
        drop.TimeOnSurface = dt * (1 - impact);
        if (drop.TimeOnSurface >= settings.SurfaceLife) return false;
        if (drop.TimeOnSurface > 0 &&
            !drop.Surface.Slide(settings.SlideSpeed * drop.TimeOnSurface, ref p.Position, ref p.Normal)) return false;
        // Consecutive hits inside the previous bead share its visible volume.
        // Each physical hit still reaches the game's wetness and reaction code.
        if (lastContact != null && lastContact.Stream == drop.Stream && SameSide(lastContact, drop) &&
            N3.DistanceSquared(lastContact.Point.Position, p.Position) < p.Radius * p.Radius)
            return false;
        lastContact = drop;
        return true;
    }

    internal void Update(float dt, N3 origin, N3 direction, bool held, in Options settings)
    {
        if (held && !firing)
        {
            stream++;
            fraction = travel = 0;
            lastOrigin = origin;
            lastDirection = direction;
        }
        firing = held;
        Drop lastContact = null;
        int kept = 0;
        for (int i = 0; i < drops.Count; i++)
        {
            var drop = drops[i];
            if (Advance(drop, dt, settings, ref lastContact)) drops[kept++] = drop;
            else Recycle(drop);
        }
        drops.RemoveRange(kept, drops.Count - kept);

        if (held && dt > 0)
        {
            // Interpolate muzzle movement and give each new particle its own
            // birth time. A slow render frame must not create one stacked blob.
            double requested = dt * (double)settings.Rate;
            double total = fraction + requested;
            double births = Math.Floor(total);
            int keptBirths = (int)Math.Min(births, settings.Capacity);
            for (int i = keptBirths - 1; i >= 0; i--)
            {
                float t = (float)((births - i - fraction) / requested);
                N3 aim = N3.Lerp(lastDirection, direction, t);
                float len = aim.Length();
                aim = len > 0 ? aim / len : direction;
                travel += settings.Speed / settings.Rate;
                var drop = Spawn(N3.Lerp(lastOrigin, origin, t), aim * settings.Speed, settings.Radius);
                if (Advance(drop, dt * (1 - t), settings, ref lastContact)) drops.Add(drop);
                else Recycle(drop);
            }
            fraction = total - births;
        }
        lastOrigin = origin;
        lastDirection = direction;
        int excess = drops.Count - settings.Capacity;
        if (excess > 0)
        {
            for (int i = 0; i < excess; i++) Recycle(drops[i]);
            drops.RemoveRange(0, excess);
        }

        Draw.Clear();
        float reach = MathF.Max(2 * settings.Radius, 1.5f * settings.Speed / settings.Rate);
        Drop previous = null;
        foreach (var drop in drops)
        {
            var p = drop.Point;
            p.BreakBefore = true;
            if (previous != null && previous.Stream == drop.Stream)
            {
                var a = previous.Point;
                float gap = N3.DistanceSquared(a.Position, p.Position);
                // Falling water accelerates. Base the gap on local packet
                // spacing, including a sweep of the nozzle during flight.
                float local = MathF.Max(reach, 2 * p.Velocity.Length() / settings.Rate);
                bool flight = p.Fresh && (a.Fresh ||
                    (a.Pinned && previous.TimeOnSurface * settings.Rate <= 1)) && gap <= local * local;
                bool trail = SameSide(previous, drop) && StrandPoint.WithinTrail(a, p, gap);
                p.BreakBefore = !(flight || trail);
            }
            Draw.Add(p);
            previous = drop;
        }
        if (held && previous != null && previous.Point.Fresh && previous.Stream == stream)
        {
            float gap = N3.DistanceSquared(previous.Point.Position, origin);
            if (gap > 1e-12f && gap <= reach * reach)
            {
                nozzle.Position = origin;
                nozzle.Coordinate = (float)(travel + fraction * settings.Speed / settings.Rate);
                nozzle.Radius = settings.Radius;
                Draw.Add(nozzle);
            }
        }
    }
}
