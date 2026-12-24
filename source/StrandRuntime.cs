using AL.H;
using Character;
using UnityEngine;
using N3 = System.Numerics.Vector3;
using NQ = System.Numerics.Quaternion;

namespace AL_FluidDynamics;

// Events are claimed by GameEmission, CameraPour or PhysicalDrips.
// No Obi controller, solver, particle or mesher is allocated on this path.
internal static partial class StrandRuntime
{
    // A standard adult model in AL is about 15–17 scene units tall. Physics,
    // tessellation and noise all use metres. Legacy outlet offsets use AL units.
    internal const float UnitsPerMetre = 10f;
    private readonly record struct Pose(Vector3 Offset, Quaternion Rotation);
    private readonly record struct Budget(PersonState Person, int Route, bool Flow);
    private static readonly Dictionary<(PersonState, int), Pose> outlets = new();
    private static Pose? savedPose;
    private static readonly List<Shot> shots = new();
    private static readonly StrandPool pools = new();
    private static readonly HashSet<long> branchedLeaks = new();
    private static readonly List<FlowBatch> pendingFlows = new();
    private static readonly Dictionary<Budget, (int points, int shots, int remaining, int primary)> counts = new();
    private static bool? last;
    private static bool scheduled;
    internal static bool Enabled => StrandConfig.UseStrands?.Value == true && Plugin.ParticlesActive;
    internal static int ActiveCount => shots.Count;
    internal static int PointCount => shots.Sum(s => s.Solver.Points.Count(p => p.Volume > 0));
    internal static int AttachedCount => shots.Sum(s => s.Contacts.Count);
    private static Vector3 Unity(N3 v) => new(v.X, v.Y, v.Z);
    private static N3 Numerics(Vector3 v) => new(v.x, v.y, v.z);

    // The preview and stage can move a root directly, without AL's H placement
    // callback. Read it once per actor, even if hundreds of points are bound.
    internal struct ActorPose
    {
        private int revision;
        private IntPtr model;
        private N3 position;
        private NQ rotation;
        internal bool Available, Placed;
        internal Renderer FaceRenderer;
        internal NQ Turn;

        internal void Read(PersonState person, float dt)
        {
            if (revision == VisibleSurface.Revision && model != IntPtr.Zero) return;
            revision = VisibleSurface.Revision;
            Available = StrandCollision.Available(person);
            if (!Available) return;
            FaceRenderer = person.Human.Face?.rendFace;
            var root = person.Human.Transform;
            var next = Numerics(root.position) / UnitsPerMetre;
            var r = root.rotation;
            var facing = new NQ(r.x, r.y, r.z, r.w);
            Turn = model == IntPtr.Zero ? NQ.Identity : facing * NQ.Conjugate(rotation);
            Placed = model != IntPtr.Zero && (model != person.Human.Pointer ||
                StrandMotion.RootJumped(next - position, Turn, dt));
            position = next;
            rotation = facing;
            model = person.Human.Pointer;
        }
    }

    // Poll from the main thread. A setting change can be delivered by the
    // config watcher, where disposing Unity resources would be unsafe.
    internal static bool SelectMode()
    {
        bool enabled = StrandConfig.UseStrands.Value;
        if (last == enabled) return enabled;
        if (last.HasValue)
        {
            if (enabled) PhysicalDrips.ClearLegacy();
            else Clear();
        }
        last = enabled;
        return enabled;
    }

    private static Transform Origin(PersonState p, int route) =>
        p.Human.GetRefTransform(route == 1 ? Table.RefObjKey.a_n_ana : Table.RefObjKey.a_n_kokan);

    internal static void Remember(PersonState person, int route)
    {
        var map = ObiFluid.Instance?._objFluidCtrls;
        if (map == null || !map.TryGetValue(person.Human, out var own) ||
            own?.Ctrls == null || route >= own.Ctrls.Length) return;
        var source = own.Ctrls[route];
        var origin = Origin(person, route);
        if (!NativeSlime.Contains(source) || source._parent == null || origin == null) return;
        outlets[(person, route)] = new(origin.InverseTransformPoint(source._parent.position),
            Quaternion.Inverse(origin.rotation) * source._parent.rotation);
    }

    internal static void Leak(PersonState person, int route, float scale)
    {
        Remember(person, route);
        var origin = Origin(person, route);
        if (origin == null) return;
        if (!outlets.TryGetValue((person, route), out var pose))
        {
            if (route == 0)
            {
                if (!savedPose.HasValue)
                {
                    var p = WorldDripSource.ReadOutletPose();
                    savedPose = new(p.offset, p.rotation);
                }
                pose = savedPose.Value;
            }
            else pose = new(Vector3.zero, Quaternion.identity);
        }
        StartFlow(person, route, IntPtr.Zero, origin, pose, scale);
    }

    internal static void PlayGame(PersonState owner, int route, ObiEmitterCtrl source, PersonState sender, bool flow)
    {
        var anchor = source._parent;
        if (anchor == null) return;
        var local = new Pose(Vector3.zero, Quaternion.identity);
        if (flow) StartFlow(sender, route, source.Pointer, anchor, local, 1);
        else shots.Add(new Shot(owner, sender, route, source.Pointer, anchor, local, false, 1));
    }

    // Sample the pregnancy multiplier only once per timed check. A native
    // return or withdrawal has its own trigger and always has scale one.
    private sealed class FlowBatch
    {
        internal PersonState Person;
        internal int Route, Remaining;
        internal IntPtr Source;
        internal Transform Anchor;
        internal Pose Local;
        internal float Scale;
        internal double Interval, Due;

        internal void Emit()
        {
            shots.Add(new Shot(Person, Person, Route, Source, Anchor, Local, true, Scale));
            Remaining--;
        }

        internal bool Tick(double now)
        {
            if (Anchor == null || !Runtime.Shown(Person.Human) || Plugin.NativeAmount.Value == 0) return false;
            if (Source == IntPtr.Zero ? !Plugin.Leak.Value : !Plugin.IncludeGameFlows.Value) return false;
            if (now < Due) return true;
            Emit();
            Due = (now - Due >= Interval ? now : Due) + Interval;
            return Remaining > 0;
        }
    }

    private static void StartFlow(PersonState person, int route, IntPtr source, Transform anchor, Pose local, float scale)
    {
        var batch = new FlowBatch
        {
            Person = person, Route = route, Source = source, Anchor = anchor, Local = local, Scale = scale,
            Remaining = StrandConfig.FlowCount.Value, Interval = StrandConfig.FlowInterval.Value
        };
        // Zero is a simultaneous burst. Every shot receives its own emission
        // sample in the calling frame, before the next simulation pass.
        if (batch.Interval == 0 && StrandConfig.MaxLeakStrandsPerOutlet.Value > 0)
            batch.Remaining = Math.Min(batch.Remaining, StrandConfig.MaxLeakStrandsPerOutlet.Value);
        do batch.Emit(); while (batch.Interval == 0 && batch.Remaining > 0);
        if (batch.Remaining == 0) return;
        batch.Due = Time.timeAsDouble + batch.Interval;
        pendingFlows.Add(batch);
    }

    internal static void CancelFlow(IntPtr source)
    {
        for (int i = pendingFlows.Count - 1; i >= 0; i--)
            if (pendingFlows[i].Source == source) pendingFlows.RemoveAt(i);
    }

    internal static void Pour(IntPtr source, int session, CameraPour.Pose nozzle)
    {
        shots.Add(new Shot(source, session, nozzle));
    }

    internal static void Stop(IntPtr source)
    {
        CancelFlow(source);
        if (StrandBursts.Stop(source)) return;
        foreach (var s in shots)
            if (s.Source == source) s.Solver.StopEmission();
    }

    internal static void Boundary()
    {
        // Existing face deposits belong to the character. They can still be
        // present when the player starts the water gun after leaving H.
        if (shots.Count == 0) StrandRenderer.Hide();
        pendingFlows.Clear();
        StrandBursts.Clear();
        foreach (var s in shots)
        {
            s.CloseEvents();
            s.Solver.ReleaseRoot();
            s.Reposition = true;
        }
    }

    internal static void Moved(Human actor = null)
    {
        if (actor == null)
        {
            foreach (var s in shots) s.Reposition = true;
            return;
        }
        foreach (var s in shots)
            foreach (var c in s.Contacts.Values)
                if (c.Person?.Human?.Pointer == actor.Pointer || c.Touch?.Person?.Human?.Pointer == actor.Pointer)
                { s.Reposition = true; break; }
    }

    internal static void Hide(PersonState person)
    {
        pendingFlows.RemoveAll(b => b.Person == person);
        StrandBursts.Hide(person);
        foreach (var s in shots)
            if (s.Sender == person || s.Owner == person) s.Solver.ReleaseRoot();
    }

    internal static void Wash(PersonState person)
    {
        ClearFace(person.Human.Pointer, true, true);
        pendingFlows.RemoveAll(b => b.Person == person);
        StrandBursts.Hide(person);
        foreach (var s in shots)
        {
            if (s.Owner == person || s.Sender == person) s.Solver.ReleaseRoot();
            foreach (var binding in s.Contacts.Values)
                if (binding.Touch?.Person == person) binding.Touch = null;
            var points = s.Solver.Points;
            for (int i = points.Count - 1; i >= 0; i--)
            {
                if (s.Contacts.TryGetValue(points[i], out var c) ? c.Person == person :
                    s.Owner == person || s.Sender == person) s.Remove(i);
            }
        }
    }

    internal static void ClearGame()
    {
        pendingFlows.RemoveAll(b => b.Source != IntPtr.Zero);
        StrandBursts.Clear();
        shots.RemoveAll(s => s.Game);
        StrandRenderer.Hide();
    }
    internal static void Clear()
    {
        scheduled = false;
        gunTarget = null;
        ClearWash();
        pendingFaces.Clear();
        pendingFlows.Clear();
        StrandBursts.Clear();
        shots.Clear();
        pools.Clear();
        branchedLeaks.Clear();
        counts.Clear();
        outlets.Clear();
        savedPose = null;
        StrandCollision.Clear();
        StrandRenderer.Clear();
    }

    // AL finalizes gaze and head pose after ordinary LateUpdate. Consume the
    // frame once before rendering, including skin bakes, anchors and collision.
    // Extra cameras must not advance emission or the solver a second time.
    internal static void Schedule() => scheduled = true;

    internal static void BeforeRender()
    {
        if (!scheduled) return;
        scheduled = false;
        if (Runtime.Transitioning || WaterGunStream.Scheduled) return;
        if (MassageScope.InWaterGun) DrawDeposits(Time.timeAsDouble);
        else if (Enabled) Tick();
    }

    internal static void Tick()
    {
        StrandBursts.Tick();
        double now = Time.timeAsDouble;
        for (int i = pendingFlows.Count - 1; i >= 0; i--)
            if (!pendingFlows[i].Tick(now)) pendingFlows.RemoveAt(i);
        DrawDeposits(now);
    }

    internal static void DrawDeposits(double now)
    {
        if (!Plugin.Enabled.Value || !StrandConfig.UseStrands.Value || Runtime.Clearing)
        {
            StrandRenderer.Hide();
            return;
        }
        if (shots.Count == 0 && pendingFaces.Count == 0) return;
        VisibleSurface.NextPose();
        StrandCollision.Begin();
        BindFaces(now, null);
        StrandRenderer.Begin();
        AdvanceShots(now, null);
        CanvasStore.FlushSlides();
        StrandRenderer.End();
        if (shots.Count == 0) { counts.Clear(); StrandCollision.Begin(); }
    }

    private static void AdvanceShots(double now, WaterJet water)
    {
        counts.Clear();
        MeasurePools(water);
        branchedLeaks.Clear();
        float dt = Time.deltaTime;
        // A new branch may only take spare slots. Reserve the existing
        // deposits across this whole outlet before processing its newest shot.
        foreach (var s in shots)
        {
            if (gunTarget != null && !s.InGun) continue;
            // Group IDs describe this pose only. Reserve the branches still
            // attached before a newer shot can draw from the same pool.
            if (s.Solver.SurfaceLeak)
                foreach (var c in s.Contacts.Values)
                    if (c.HasNeighbor && c.LastGroup != 0 && c.Branch is { BreakBefore: false, Supported: true })
                        branchedLeaks.Add(c.LastGroup);
            var key = s.Outlet;
            counts.TryGetValue(key, out var budget);
            s.Existing = s.Primary = 0;
            foreach (var p in s.Solver.Points)
            {
                if (p.Volume <= 0) continue;
                s.Existing++;
                if (!p.Secondary) s.Primary++;
            }
            budget.remaining += s.Existing;
            budget.primary += s.Primary;
            counts[key] = budget;
        }
        // Newest emissions and the newest free end of each stream get priority.
        for (int n = shots.Count - 1; n >= 0; n--)
        {
            var s = shots[n];
            if (gunTarget != null && !s.InGun) continue;
            var key = s.Outlet;
            var used = counts[key];
            used.remaining -= s.Existing;
            used.primary -= s.Primary;
            counts[key] = used;
            int limit = s.Face != null ? FaceCapacity : (s.Flow ? Plugin.NativeMaxParticles : Plugin.GameMaxParticles).Value;
            int cap = s.Face != null ? 0 : (s.Flow ? StrandConfig.MaxLeakStrandsPerOutlet : StrandConfig.MaxGameStrandsPerOutlet).Value;
            if ((cap > 0 && used.shots >= cap) || used.points >= limit)
            { shots.RemoveAt(n); continue; }
            s.AvailablePoints = limit - used.points - used.remaining;
            s.Step(dt, now);
            s.Trim(ref used.points, limit, now, used.primary);
            if (!s.Solver.Emitting && s.Solver.Points.Count == 1 && s.Solver.Points[0].Volume <= 0)
            { shots.RemoveAt(n); continue; }
            used.shots++;
            counts[key] = used;
            StrandRenderer.Add(s.Solver, whiteOpacity: s.Face != null ? 0 :
                s.Flow ? 1f - .01f * StrandConfig.LeakWhiteTransparency.Value : -1f);
        }
    }

    // Read last frame's settled contacts before any shot moves. A pour,
    // external shot, residual drip and secondary strand can all share a pool.
    private static void MeasurePools(WaterJet water)
    {
        pools.TrackIdle = StrandConfig.IdleDropLifetime.Value > 0 || water != null;
        pools.Begin(StrandConfig.PoolVolume.Value, StrandConfig.PoolBeadSpacing.Value);
        foreach (var shot in shots)
        {
            if (gunTarget != null && !shot.InGun) continue;
            foreach (var (p, c) in shot.Contacts)
                if (gunTarget == null || c.Person == gunTarget) pools.Add(p, c);
        }
        if (water != null) WaterGunStream.JoinPools(water, pools);
        pools.Resolve();
        pools.Clear();
    }

    private sealed class Contact : StrandPool.Member
    {
        internal VisibleSurface Face;
        internal PersonState Person;
        internal double Start;
        internal N3 Offset;
        internal float Travel;
        internal CanvasStore.StrandSlot Slot;
        internal float Side;
        internal Contact Touch;
        internal N3 TouchPosition;
        internal float ClosestGap;
        internal N3 BeforeSlide, FaceVelocity;
        internal float FaceIdle;
        internal bool Shed;
        internal bool FaceAnchor;
        internal StrandPoint Branch;

        internal bool ResolveFace(Renderer current, out bool changed)
        {
            changed = false;
            if (!FaceAnchor) return true;
            if (current == null) return false;
            if (Face.Renderer == current) return true;
            var replacement = Face.Rebind(current);
            if (replacement == null) return false;
            Face = replacement;
            changed = true;
            return true;
        }
    }

    private sealed partial class Shot
    {
        internal readonly PersonState Owner, Sender;
        internal readonly int Route;
        internal readonly IntPtr Source;
        internal bool Game => Source != IntPtr.Zero;
        // Lifecycle follows the native source. Physics and quotas follow the
        // type of flow, including withdrawal and mouth return from AL.
        internal readonly bool Flow;
        internal readonly StrandSolver Solver;
        internal readonly Dictionary<StrandPoint, Contact> Contacts = new();
        internal bool Reposition, InGun;
        internal int AvailablePoints, Existing, Primary;
        internal Budget Outlet => new(Face == null && Flow && Plugin.ShareLeakageLimit.Value ? null : Owner, Route, Flow);
        private readonly Transform anchor;
        private readonly Pose pose;
        private N3 launch;
        private readonly int cameraSession;
        private Vector3 nozzleVelocity;
        private bool eventsClosed;
        private bool aimPending, tracedFlight;
        private readonly bool worldDown;
        private readonly Action<StrandPoint, float> collide;
        private double time;
        private float stepSeconds;

        internal Shot(PersonState owner, PersonState sender, int route, IntPtr source, Transform tr, Pose local,
            bool flow, float scale)
        {
            Owner = owner; Sender = sender; Route = route; Source = source; anchor = tr; pose = local;
            Flow = flow;
            float amount = (flow ? Plugin.NativeAmount : Plugin.GameAmount).Value * scale;
            float speed = flow ? StrandConfig.LeakSpeed.Value * Plugin.NativeSpeed.Value :
                StrandConfig.GameSpeed.Value * Plugin.GameSpeed.Value;
            var r = System.Random.Shared;
            worldDown = flow && StrandConfig.LeakDownward.Value;
            // The native withdrawal nozzle can face upwards. A gravity-driven
            // leak still follows the moving outlet but uses a world-space cone.
            launch = EmissionMath.Vary((worldDown ? -N3.UnitY : N3.UnitZ) * speed,
                flow ? StrandConfig.LeakAngle.Value : EmissionVariation.Angle.Value,
                flow ? StrandConfig.LeakVariation.Value : EmissionVariation.Speed.Value,
                r.NextSingle(), r.NextSingle(), r.NextSingle());
            Sample(out var origin, out var velocity);
            Solver = new(StrandConfig.Create(amount, leak: flow), origin, velocity) { MouthSource = flow && route == 2 };
            Solver.Settings.Residual = flow;
            collide = Collide;
            if (Plugin.Debug.Value) Plugin.Trace($"Strand start game={Game}, route={route}, flow={Flow}, owner={owner.Key}, origin={origin}, v={velocity}, rate={Solver.Settings.FlowRate}.");
        }

        // Camera pour always starts on the nozzle axis at the nominal speed.
        // Only ordinary shots and leaks sample their configured spread.
        internal Shot(IntPtr source, int session, CameraPour.Pose nozzle)
        {
            Source = source; Route = 2;
            cameraSession = session;
            var origin = Numerics(nozzle.Origin) / UnitsPerMetre;
            float speed = StrandConfig.GameSpeed.Value * Plugin.GameSpeed.Value;
            nozzleVelocity = Vector3.forward * speed;
            launch = Numerics(nozzle.Rotation * nozzleVelocity);
            aimPending = true;
            var settings = StrandConfig.Create(Plugin.GameAmount.Value);
            settings.FreeJet = true;
            settings.ResidueFraction = 0;
            Solver = new(settings, origin, launch);
            Solver.OnEmit = index => CameraPour.Emitted(cameraSession, index);
            collide = Collide;
            if (Plugin.Debug.Value) Plugin.Trace($"Camera strand frame={Time.frameCount}, scale={Time.timeScale}, origin={origin}, v={launch}, rate={settings.FlowRate}.");
        }

        internal void CloseEvents()
        {
            eventsClosed = true;
            Solver.OnEmit = null;
        }

        private void Aim(N3 origin, CameraPour.Pose nozzle)
        {
            aimPending = false;
            float speed = launch.Length();
            if (speed == 0) return;
            // Sample once after AL has posed the characters. Do not bend the
            // stream towards a moving target or draw a mark along the sightline.
            var aimForward = nozzle.Rotation * Vector3.forward;
            var aimStart = nozzle.Eye + aimForward * Vector3.Dot(nozzle.Origin - nozzle.Eye, aimForward);
            // Even in open space converge on the sightline at normal camera
            // pouring distance. This point is only for launch compensation.
            bool aimed = StrandCollision.Aim(aimStart, aimForward, out var point);
            if (!aimed) point = aimStart + aimForward * (.8f * UnitsPerMetre);
            var offset = Numerics(point) / UnitsPerMetre - origin;
            launch = StrandSolver.AimVelocity(Solver.Settings, offset, speed);
            nozzleVelocity = Quaternion.Inverse(nozzle.Rotation) * Unity(launch);
            if (Plugin.Debug.Value) Plugin.Trace($"Camera aim frame={Time.frameCount}, surface={aimed}, target={point}, v={launch}.");
        }

        private void Sample(out N3 root, out N3 velocity)
        {
            velocity = worldDown ? launch : Numerics(anchor.rotation * pose.Rotation * Unity(launch));
            if (!Flow)
            {
                root = Numerics(anchor.TransformPoint(pose.Offset + Plugin.GameOffset)) / UnitsPerMetre;
                return;
            }
            var origin = anchor.TransformPoint(pose.Offset);
            // The constructor may run before AL poses the skin. The first
            // packet, like later ones, is born in Step after NextPose.
            if (Route == 2)
            {
                var mouth = StrandCollision.Mouth(Sender, origin, Solver != null);
                origin = mouth.inside;
                if (worldDown && launch.LengthSquared() > 0)
                {
                    // Launch along the opening, not down into the tongue. The
                    // hands set the reach only. Gravity curves the stream.
                    float speed = launch.Length();
                    float reach = speed;
                    if (mouth.palms.HasValue && Solver.Emitting)
                    {
                        var gap = Numerics(mouth.palms.Value - origin) / UnitsPerMetre;
                        float fallSpeed = MathF.Sqrt(2 * Solver.Settings.Gravity.Length() * gap.Length());
                        reach = StrandSolver.AimVelocity(Solver.Settings, gap, speed + fallSpeed).Length();
                    }
                    var scatter = Quaternion.FromToRotation(Vector3.down, mouth.axis) * Unity(launch);
                    velocity = Numerics(scatter + mouth.axis * (reach - speed));
                }
            }
            else if (Solver != null) origin = StrandCollision.LeakRoot(Sender, Route, origin);
            root = Numerics(origin + anchor.TransformVector(Plugin.DripOffset)) / UnitsPerMetre;
        }

        private void Collide(StrandPoint p, float step)
        {
            if (!p.Visible) return;
            var face = StrandCollision.Hit(Unity(p.Previous * UnitsPerMetre), Unity(p.Position * UnitsPerMetre),
                (Face != null ? p.Radius : (Flow ? StrandConfig.LeakContactRadius : StrandConfig.ContactRadius).Value) * UnitsPerMetre,
                Sender, p.ReattachTime > 0, Solver.MouthSource && (p.ReattachTime > 0 || p == Solver.Points[0]),
                out var person, out var location, out var normal, out var slot, paint: Face == null && !InGun && !p.Rinsed,
                skipBodyOnly: Flow && !Solver.MouthSource && Face == null);
            if (face == null) return;
            if (Solver.Settings.FreeJet && Contacts.Count == 0 && Plugin.Debug.Value)
                Plugin.Trace($"Camera impact frame={Time.frameCount}, age={Solver.Age:F3}, position={location}, surface={face.Renderer?.name ?? "world"}.");
            Contacts[p] = new Contact { Face = face, Person = person, Start = time, Slot = slot,
                FaceAnchor = person != null && face.Renderer != null && face.Renderer == person.Human.Face?.rendFace,
                Side = Vector3.Dot(face.TriangleNormal(), normal) < 0 ? -1 : 1 };
            // Only native emissions have a corresponding game contact.
            // Pin clears Fresh. Surface movement never replays this impact.
            if (!InGun && Game && !eventsClosed && p.Fresh && !p.Secondary && person != null && !slot.Accessory)
            {
                if (Solver.Settings.FreeJet) CameraPour.Impact(cameraSession, person, location);
                else NativeShotContact.Dispatch(person, location);
            }
            p.Pin(Numerics(location) / UnitsPerMetre, Numerics(normal));
        }

        private static N3 Tension(N3 d, float rest)
        {
            float length = d.Length();
            return length > rest ? d * ((length - rest) / length) : default;
        }

        private void ReadAnchor(StrandPoint p, Contact c, float dt)
        {
            c.Slid = false;
            c.SlideDelta = default;
            p.AnchorTurn = NQ.Identity;
            if (c.Person != null)
            {
                if (InGun && c.Person != gunTarget) { p.Visible = false; return; }
                ref var pose = ref c.Person.StrandPose;
                pose.Read(c.Person, dt);
                if (!pose.Available) { p.Visible = false; return; }
                p.AnchorTurn = pose.Turn;
                if (!c.ResolveFace(pose.FaceRenderer, out var changed)) { p.Visible = false; return; }
                p.Placed = Reposition || pose.Placed || changed;
            }
            if (!c.Face.Read(out var position))
            {
                if (c.Slot.Key != null)
                {
                    // Keep the triangle and weights while the matching skin,
                    // hair, garment or accessory is being rebuilt.
                    var replacement = c.Face.RebindSlot(c.Slot);
                    if (replacement == null || !replacement.Read(out position)) { p.Visible = false; return; }
                    c.Face = replacement;
                    p.Placed = true;
                }
                else if (!c.Face.Exists)
                {
                    if (Face != null) { p.Volume = p.Radius = 0; p.Visible = false; Contacts.Remove(p); return; }
                    Contacts.Remove(p);
                    p.Unpin(Solver.Settings.ReattachDelay);
                    p.Visible = true;
                    return;
                }
                else { p.Visible = false; return; }
            }
            if (!p.Visible) p.Placed = true;
            p.Visible = true;
            c.BeforeSlide = Numerics(position) / UnitsPerMetre + c.Offset;
            p.AnchorDelta = c.BeforeSlide - p.Position;
        }

        private void Follow(int i, StrandPoint p, Contact c, float dt)
        {
            var normal = Numerics(c.Face.TriangleNormal()) * c.Side;
            if (normal.LengthSquared() < .5f) normal = p.Normal;
            if (p.Placing)
            {
                p.Pin(c.BeforeSlide, normal);
                return;
            }
            var center = c.BeforeSlide - c.Offset;
            StrandMotion.SampleAnchor(p, p.AnchorDelta, dt, false, Solver.Settings);
            float limit = Face != null ? float.PositiveInfinity : (Flow ? StrandConfig.LeakSlideLimit : StrandConfig.SlideLimit).Value;
            // Only independent drops spend a finite slide budget. Retained
            // beads track their own surface, even in a multi-actor pool.
            bool flowing = c.Pool == StrandPool.Phase.Flowing || p.Rinsed;
            float remaining = flowing ? float.PositiveInfinity :
                c.Pool == StrandPool.Phase.Bead ? 0 : limit - c.Travel;
            if (remaining > 0 && dt > 0)
            {
                var list = Solver.Points;
                var pull = N3.Zero;
                // Both neighbours must be read in the previous pose. In this
                // forward walk only the left-hand point has already moved.
                if (i > 0 && !p.BreakBefore && !p.Gap && list[i - 1].Visible)
                {
                    var previous = list[i - 1];
                    pull += Tension(previous.Position - previous.AnchorDelta - p.Position, p.RestLength);
                }
                if (i + 1 < list.Count && !list[i + 1].BreakBefore && !list[i + 1].Gap && list[i + 1].Visible)
                    pull += Tension(list[i + 1].Position - p.Position, list[i + 1].RestLength);
                var gravity = Solver.Settings.Gravity;
                float speed = Face?.Speed ?? (Flow ? StrandConfig.LeakSlideSpeed : StrandConfig.SlideSpeed).Value;
                if (flowing)
                {
                    if (speed == 0) speed = Flow ? StrandPool.LeakSpeed : StrandPool.ShotSpeed;
                    speed *= c.SpeedScale;
                }
                float tension = (Flow ? StrandConfig.LeakPullSlide : StrandConfig.PullSlide).Value;
                var drip = StrandRegrowth.Slide(gravity, p.AnchorAcceleration, Solver.Settings.Inertia, speed);
                var velocity = StrandRegrowth.SurfaceVelocity(drip, pull * tension, normal, flowing);
                if (p.Rinsed)
                {
                    // A hit entrains this deposit, even if it used to be the
                    // fixed bead at the end of a trail.
                    p.ClearTrail();
                    velocity = StrandRegrowth.SurfaceVelocity(-N3.UnitY * p.WashSpeed, default, normal, true);
                }
                else if (Face != null && !FollowFace(p, c, normal, dt, ref velocity)) return;
                var shift = velocity * dt;
                float distance = shift.Length();
                if (distance > remaining) shift *= remaining / distance;
                if (distance > 0 && c.Person != null)
                {
                    var position = Unity(center * UnitsPerMetre);
                    var slot = c.Slot;
                    var start = c.Face.Weights;
                    var moved = c.Face.Slide(position, Unity(shift * UnitsPerMetre), ref slot, Face != null);
                    if (moved.Read(out var at))
                    {
                        if (c.Face != moved && c.Touch != null && moved.SharesSkinVertex(c.Touch.Face))
                            c.Touch = null;
                        float movedDistance = (at - position).magnitude / UnitsPerMetre;
                        // Ignore the round trip through world and solver coordinates.
                        if (movedDistance > 1e-6f)
                        {
                            c.Slid = true;
                            if (!InGun && !p.Rinsed && Face == null && StrandConfig.PaintOnContact.Value && Plugin.SkinPaintRadius.Value > 0)
                                CanvasStore.QueueSlide(c.Person, c.Slot, c.Face, start, slot, moved, at - position);
                        }
                        if (c.Face != moved)
                            c.FaceAnchor = moved.Renderer != null && moved.Renderer == c.Person.StrandPose.FaceRenderer;
                        c.Face = moved;
                        c.Slot = slot;
                        c.Travel += movedDistance;
                        center = Numerics(at) / UnitsPerMetre;
                        var direction = Numerics(moved.TriangleNormal()) * c.Side;
                        if (direction.LengthSquared() > .5f) normal = direction;
                    }
                }
                else if (c.Person == null)
                {
                    c.Offset += shift;
                    c.Travel += shift.Length();
                }
            }
            var next = center + c.Offset;
            c.SlideDelta = next - c.BeforeSlide;
            p.AnchorDelta = next - p.Position;
            p.Pin(next, normal);
        }

        internal void Step(float dt, double now)
        {
            time = now;
            var points = Solver.Points;
            N3 root = points[0].Position, velocity = default;
            // AL can poll camera input while scaled animation time is stopped.
            // Limit the alternate clock to this mode and this kind of jet.
            if (Solver.Settings.FreeJet && dt == 0 && CameraPour.Active(cameraSession)) dt = Time.unscaledDeltaTime;
            stepSeconds = dt;
            if (Solver.RootPinned)
            {
                if (Solver.Settings.FreeJet)
                {
                    if (CameraPour.Active(cameraSession))
                    {
                        var nozzle = CameraPour.Sample();
                        root = Numerics(nozzle.Origin) / UnitsPerMetre;
                        launch = Numerics(nozzle.Rotation * nozzleVelocity);
                        if (aimPending) Aim(root, nozzle);
                    }
                    velocity = launch;
                }
                else if (anchor == null || !Runtime.Shown(Sender.Human)) Solver.ReleaseRoot();
                else Sample(out root, out velocity);
            }
            if (Contacts.Count > 0)
            {
                var settings = Solver.Settings;
                settings.Inertia = StrandConfig.Inertia.Value;
                settings.MotionSmoothing = StrandConfig.MotionSmoothing.Value;
                settings.SwingDamping = StrandConfig.SwingDamping.Value;
                // Sample every support before sliding even the first one.
                // The last binding can be the only one already in the new pose.
                foreach (var p in points)
                {
                    p.AnchorDelta = default;
                    if (Contacts.TryGetValue(p, out var c)) ReadAnchor(p, c, dt);
                }
                if (Solver.RootPinned && !settings.FreeJet)
                    points[0].AnchorDelta = root - points[0].Position;
                StrandMotion.Prepare(points, dt);
                for (int i = 0; i < points.Count; i++)
                {
                    var p = points[i];
                    if (p.Visible && Contacts.TryGetValue(p, out var c)) Follow(i, p, c, dt);
                }
                if (Solver.RootPinned && !settings.FreeJet)
                {
                    StrandMotion.SampleAnchor(points[0], points[0].AnchorDelta, dt, points[0].Placing, settings);
                    points[0].Position = root;
                }
                StrandMotion.Follow(points, dt <= 0, settings);
                if (Solver.SurfaceLeak && dt > 0) DrainOverhang(dt);
                Regrow(dt);
            }
            Reposition = false;
            Solver.Advance(dt, root, velocity, collide);
            if (Solver.MouthSource && (Solver.RootPinned || Contacts.ContainsKey(points[0])))
                CheckMouthPath();
            if (Solver.Settings.FreeJet && !tracedFlight && points.Count > 1 && Plugin.Debug.Value)
            {
                tracedFlight = true;
                Plugin.Trace($"Camera flight frame={Time.frameCount}, dt={dt:F4}, points={points.Count - 1}, lead={points[^1].Position}.");
            }
        }

        // A closing jaw can pass through the middle of an existing link even
        // when neither drop moves through a triangle. Keep both deposits and
        // separate only the obstructed link. Placement is handled by StrandMotion.
        private void CheckMouthPath()
        {
            var points = Solver.Points;
            if (!StrandCollision.Available(Sender)) return;
            for (int i = 1; i < points.Count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                if (b.BreakBefore || b.Gap || a.Placing || b.Placing || !a.Visible || !b.Visible) break;
                if (StrandCollision.CrossesMouth(Sender, Unity(a.Position * UnitsPerMetre), Unity(b.Position * UnitsPerMetre)))
                {
                    Solver.SeparateAt(i);
                    break;
                }
                if (b.Pinned) break;
            }
        }

        internal void Remove(int i)
        {
            if (Solver.Points[i].Secondary) Solver.Points[i].BreakBefore = true;
            Contacts.Remove(Solver.Points[i]);
            Solver.RemoveDrop(i);
        }

        internal void Trim(ref int used, int limit, double now, int primaryReserve)
        {
            var points = Solver.Points;
            StrandMotion.Classify(points);
            float lifetime = Face?.Lifetime ?? (Flow ? Plugin.DripLifetime : Plugin.GameLifetime).Value;
            float idleLimit = Face != null ? 0 : StrandConfig.IdleDropLifetime.Value;
            // Keep the root slot even for a limit of one. A moving drop has
            // priority over the source residue when the budget is exhausted.
            for (int i = 1; i <= points.Count; i++)
            {
                int index = i == points.Count ? 0 : i;
                var p = points[index];
                if (p.Volume <= 0) continue;
                float age = p.Age, expiry = lifetime;
                if (Contacts.TryGetValue(p, out var c) && c.Person == null)
                {
                    age = (float)(now - c.Start);
                    expiry = Plugin.GroundLifetime.Value;
                }
                else if (Face != null && c != null)
                {
                    c.FaceIdle = c.Pool == StrandPool.Phase.Flowing && c.Slid ? 0 : c.FaceIdle + stepSeconds;
                    age = c.FaceIdle;
                }
                else if (!p.Supported)
                {
                    age = p.Age - p.LastSupported;
                    expiry = Face != null ? .4f : (Flow ? StrandConfig.LeakAirLifetime : StrandConfig.AirLifetime).Value;
                }
                // Secondary chains are appended after all original packets.
                // Keep space for the root (visited last) and older originals.
                int reserve = p.Secondary ? primaryReserve + (points[0].Volume > 0 ? 1 : 0) : 0;
                if (p.Rinsed) p.WashLeft -= stepSeconds;
                if (used + reserve >= limit || (expiry > 0 && age >= expiry) || (p.Rinsed && p.WashLeft <= 0) ||
                    (c?.Person != null && c.ExpiredIdle(points, index, stepSeconds, idleLimit)))
                {
                    Remove(index);
                    if (index != 0) i--;
                    continue;
                }
                used++;
                float fade = Math.Min(expiry, Face != null ? (p.Supported ? 1f : .1f) :
                    (Flow ? StrandConfig.LeakFadeDuration : StrandConfig.FadeDuration).Value);
                p.Fade = fade > 0 ? Math.Clamp((expiry - age) / fade, 0, 1) : 1;
                if (p.Rinsed) p.Fade = Math.Min(p.Fade, 5 * p.WashLeft / p.WashDuration);
            }
        }
    }
}
