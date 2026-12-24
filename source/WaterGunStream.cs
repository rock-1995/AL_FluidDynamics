using AL;
using BepInEx.Configuration;
using Character;
using HarmonyLib;
using Obi;
using UnityEngine;
using Group = Character.HumanFluidFlow.GroupList.Group;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static class WaterGunStream
{
    internal const string GroupName = "13 Water gun";
    private const float Units = StrandRuntime.UnitsPerMetre;
    private const float DefaultSlideSpeed = .18f;
    private static ConfigEntry<bool> enabled, paintSkin;
    private static ConfigEntry<float> speed, rate, radius, gravity, lifetime, slide, stay, gloss, refraction, variation;
    private static ConfigEntry<int> capacity, sides;
    private static WaterGunObiFFEmitKeyPress gun;
    private static WaterGunObiCollision receiver;
    private static ObiEmitter emitter;
    private static ObiFluidSurfaceMesher hidden;
    private static PersonState target;
    private static Material clear;
    private static WaterJet jet;
    internal static bool Active => jet != null;
    internal static bool Scheduled => scheduled;
    internal static bool ShowPaint => paintSkin.Value;
    internal static bool Owns(Human person) => target != null && target.Human.Pointer == person.Pointer;
    private static bool scheduled, refresh, reportedHit;
    private static readonly List<(Vector3 point, Vector3 normal)> hits = new();
    private static readonly List<(Vector3 point, Vector3 direction)> nativeHits = new();
    private static readonly Dictionary<IntPtr, VisibleSurface.BodySkin> bodies = new();

    internal static void Configure(ConfigFile file)
    {
        int order = 1000;
        ConfigEntry<T> Option<T>(string key, T value, string label, string text, AcceptableValueBase range = null) =>
            file.Bind(GroupName, key, value, NumericInput.Describe(key, label, order--, text, range));
        ConfigEntry<float> Slider(string key, float value, float min, float max, string label, string text) =>
            Option(key, value, label, text, new AcceptableValueRange<float>(min, max));

        enabled = Option("ReplaceWaterGun", true, "Use clear water particles",
            "Replace the original spray in both firing modes. Turn off to restore the game's water gun.");
        paintSkin = Option("PaintSkin", false, "Paint water on skin and clothing",
            "Show new water marks on the face, body and clothing. Turning this off still washes existing liquid. Wetness, reactions and 3D water remain active.");
        speed = Slider("LaunchSpeedPercent", 100, 10, 300, "Launch speed (%)",
            "Scale muzzle velocity independently of particle rate. At 100 the gun uses its original launch speed. Set flight gravity to 0.6 to match the original arc.");
        rate = Slider("EmissionRatePercent", 65.45851f, 5, 200, "Particle rate (%)",
            "At 100 the two modes emit 400 and 500 particles per second. Rate also affects hit frequency and wetness.");
        radius = Slider("RadiusMm", 2.209607f, .5f, 15, "Particle radius (mm)",
            "Set the radius of airborne water and sliding drops. This also sets the contact radius.");
        gravity = Slider("Gravity", 9.81f, 0, 9.81f, "Flight gravity (m/s²)",
            "Set the downward acceleration of airborne water. The original gun uses 0.6.");
        lifetime = Slider("FlightLifetime", 1, .1f, 5, "Flight lifetime (s)",
            "Remove airborne particles after this many seconds. Increasing this also increases range.");
        slide = Slider("SlideSpeed", DefaultSlideSpeed, 0, 1, "Surface flow speed (m/s)",
            "Set downhill speed on a vertical surface. Zero stops independent drops. Flowing pools then use the default speed.");
        stay = Slider("SurfaceLifetime", 1.5f, 0, 10, "Surface lifetime (s)",
            "Set how long 3D drops remain after impact. Zero hides them without changing painted marks.");
        variation = Slider("WidthVariation", .12f, 0, .6f, "Water width variation",
            "Vary the visible width along the moving water. Zero gives a uniform jet. The collision radius stays the same.");
        gloss = Slider("HighlightStrength", 10, 0, 10, "Water highlight strength",
            "Control reflections on the clear jet and surface drops.");
        refraction = Slider("RefractionLength", .1f, 0, .1f, "Water refraction strength",
            "Control background distortion for this gun. Zero disables the camera color request.");
        capacity = Option("ParticleLimit", 1500, "Water particle limit",
            "Replace the oldest water particles at this limit. Lower values reduce the cost of long sprays.",
            new AcceptableValueRange<int>(32, 5000));
        sides = Option("TubeSides", 6, "Water mesh sides",
            "Set the roundness of the jet and drops. Lower values reduce the triangle count.",
            new AcceptableValueRange<int>(4, 24));
        gloss.SettingChanged += Refresh;
        refraction.SettingChanged += Refresh;
    }

    private static void Refresh(object sender, EventArgs args) => refresh = true;

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(WaterGunFFDecalProc), nameof(WaterGunFFDecalProc.Decale)),
            prefix: new HarmonyMethod(typeof(WaterGunStream), nameof(BeforeDecal)),
            finalizer: new HarmonyMethod(typeof(WaterGunStream), nameof(AfterDecal)));
        harmony.Patch(AccessTools.Method(typeof(WaterGunObiFFEmitKeyPress), "Start"),
            postfix: new HarmonyMethod(typeof(WaterGunStream), nameof(Ready)));
        harmony.Patch(AccessTools.Method(typeof(ObiEmitter), nameof(ObiEmitter.SimulationStart)),
            prefix: new HarmonyMethod(typeof(WaterGunStream), nameof(BeforeStep)),
            finalizer: new HarmonyMethod(typeof(WaterGunStream), nameof(AfterStep)));
        CanvasStore.InstallGun(harmony);
    }

    private static void Ready(WaterGunObiFFEmitKeyPress __instance) => gun = __instance;

    // Both streams use this projection. A disabled decal can still deliver a
    // local wash mask, but must never add a visible mark to a garment.
    private static bool BeforeDecal(Vector3 __0, Vector3 __1)
    {
        if (!Plugin.Enabled.Value) return true;
        var human = target?.Human ?? WaterGunScene.Instance?._obiCollision?._human;
        if (jet == null && target != null && StrandRuntime.HasGunDeposits)
            nativeHits.Add((__0, __1));
        try { return CanvasStore.GunDecal(human, paintSkin.Value); }
        catch (Exception ex) { Plugin.Error("Water gun projection", ex); return paintSkin.Value; }
    }

    private static void AfterDecal()
    {
        try { CanvasStore.EndGunDecal(); }
        catch (Exception ex) { Plugin.Error("Restore water gun projection", ex); }
    }

    // The original input task owns speed between solver steps. Suppress only
    // this gun's emission during the native step, leaving its solver and
    // collider handles available to the water gun's gameplay callback.
    private static void BeforeStep(ObiEmitter __instance, out float __state)
    {
        __state = 0;
        if (emitter is null || emitter.Pointer != __instance.Pointer) return;
        __state = __instance.speed;
        __instance.speed = 0;
    }

    private static void AfterStep(ObiEmitter __instance, float __state)
    {
        if (__state != 0) __instance.speed = __state;
    }

    internal static void Poll(WaterGunScene scene)
    {
        var hit = scene != null && scene._isWaterGunInit && Plugin.Enabled.Value && !Runtime.Clearing
            ? scene._obiCollision : null;
        if (hit == null || !Runtime.Alive(hit._human))
        {
            Release();
            return;
        }
        var source = enabled.Value && gun != null ? gun._emitter : null;
        if (source != null && (source.solver == null || source.solver != hit._solver)) source = null;
        if (receiver != hit || target?.Human.Pointer != hit._human.Pointer)
        {
            Release();
            receiver = hit;
            target = Runtime.Register(hit._human);
            target.Human = hit._human;
            StrandRuntime.SetGunTarget(target);
        }
        scheduled = true;
        if (emitter != source) ReleaseJet();
        if (source == null) return;
        if (refresh || clear == null)
        {
            clear = StrandRenderer.ClearWater(gloss.Value, refraction.Value);
            refresh = false;
            if (clear == null) { ReleaseJet(); return; }
        }
        if (jet == null)
        {
            emitter = source;
            jet = new WaterJet(Contact);
            var mesher = source.GetComponent<ObiFluidSurfaceMesher>();
            if (mesher != null && mesher.enabled)
            {
                hidden = mesher;
                hidden.enabled = false;
            }
        }
    }

    private static N3 ToParticle(Vector3 v) => new N3(v.x, v.y, v.z) / Units;
    private static Vector3 ToWorld(N3 v) => new Vector3(v.X, v.Y, v.Z) * Units;
    private static N3 Direction(Vector3 v) => new(v.x, v.y, v.z);

    internal static void BeforeRender()
    {
        if (!scheduled) return;
        scheduled = false;
        if (!WaterGunScene.IsWaterGunInit || target == null || !Runtime.Alive(target.Human))
        {
            // Native teardown can start between LateUpdate and rendering.
            Release();
            StrandRuntime.DrawDeposits(Time.timeAsDouble);
            return;
        }
        // The burst task stays alive throughout the native 10-50 ms pauses.
        // On release the game cancels it and clears the token source.
        if (emitter == null || gun == null) ReleaseJet();
        bool laser = jet != null && gun.IsLaser;
        bool held = jet != null && (emitter.speed > 0 || (!laser && gun._cts != null && !gun._cts.IsCancellationRequested));
        ResetHit();
        if (!held && (jet == null || jet.Count == 0) && !StrandRuntime.HasGunDeposits)
        {
            nativeHits.Clear();
            StrandRenderer.Hide();
            return;
        }
        VisibleSurface.NextPose();
        StrandCollision.Begin();
        if (StrandCollision.Collectible(target))
        {
            Collect(Group.Face);
            Collect(Group.Body);
            Collect(Group.Cloth);
            StrandCollision.CollectWaterAccessories(target);
            if (StrandConfig.HitHair.Value) WearSurfaces.Discover(target, water: true);
        }
        StrandCollision.WaterSurfacesReady();
        StrandRuntime.PrepareWash(target, slide.Value, stay.Value,
            held || jet?.Count > 0 || nativeHits.Count > 0);
        foreach (var hit in nativeHits)
        {
            var start = ToParticle(hit.point);
            StrandRuntime.WashSweep(start, start + Direction(hit.direction.normalized) * (.1f / Units), radius.Value * .001f);
        }
        nativeHits.Clear();
        if (jet == null)
        {
            StrandRenderer.Begin();
            StrandRuntime.DrawWithWater(null, target);
            StrandRenderer.End();
            return;
        }
        var tr = emitter.transform;
        var axis = tr.TransformVector(Vector3.forward);
        float native = laser ? gun._param.EmitLaserSpeed : gun._param.EmitMachinegunSpeed;
        var settings = new WaterJet.Options
        {
            // The original disk is scaled along local Z. Its solver caps the
            // resulting velocity at 50 world units/s, but emits by nominal speed.
            Speed = Math.Min(50, native * axis.magnitude) / Units * (speed.Value * .01f),
            Rate = native / .1f * (rate.Value * .01f),
            Radius = radius.Value * .001f, Gravity = gravity.Value, FlightLife = lifetime.Value,
            SlideSpeed = slide.Value, SurfaceLife = stay.Value, Capacity = capacity.Value
        };
        hits.Clear();
        jet.Update(Time.deltaTime, ToParticle(tr.position), Direction(axis.normalized), held, settings);
        WaterGunHits.Dispatch(receiver, target, hits);
        reportedHit = hits.Count != 0 && receiver._isHit;
        StrandRenderer.DrawWater(jet, sides.Value, variation.Value, clear, target);
    }

    // Ordinary CanvasStore tracking is suspended while a water gun scene is
    // active. Use this target's live canvases and separate hair/accessory caches.
    private static void Collect(Group group)
    {
        var list = target.Human.FluidFlow?.List?.Get(group)?.CanvasList;
        if (list == null) return;
        for (int j = 0; j < list.Count; j++)
        {
            var canvas = list[j];
            if (canvas == null || !canvas.Initialized) continue;
            var surfaces = canvas.Surfaces;
            if (surfaces == null) continue;
            bool body = group == Group.Body;
            if (body)
            {
                if (!bodies.TryGetValue(canvas.Pointer, out var skin))
                    bodies.Add(canvas.Pointer, skin = new VisibleSurface.BodySkin());
                skin.Observe(canvas, null);
            }
            for (int i = 0; i < surfaces.Count; i++)
                StrandCollision.Add(surfaces[i].Renderer, target, group == Group.Cloth,
                    slot: group == Group.Cloth ? CanvasStore.StrandSlot.ForCloth(null, i, default)
                        : new CanvasStore.StrandSlot(null, i, body));
        }
    }

    private static WaterJet.ISurface Contact(StrandPoint point, out float fraction)
    {
        var face = StrandCollision.Hit(ToWorld(point.Previous), ToWorld(point.Position),
            point.Radius * Units, null, false, false, out var owner, out var location, out var normal,
            out var slot, out fraction, paint: false);
        StrandRuntime.WashSweep(point.Previous, face == null ? point.Position : ToParticle(location), point.Radius);
        if (face == null) return null;
        // The native receiver maps each event to the nearest body handle.
        // Never project through an intervening lock of hair, accessory or wall.
        if (owner != null && !slot.Hair && !slot.Accessory) hits.Add((location, normal));
        point.Pin(ToParticle(location), Direction(normal));
        return new Binding(face, slot, Vector3.Dot(face.TriangleNormal(), normal) < 0 ? -1 : 1, point.Radius);
    }

    internal static void JoinPools(WaterJet water, StrandPool pools)
    {
        foreach (var (point, surface) in water.Attached())
            if (surface is Binding b) pools.Add(point, b);
    }

    private sealed class Binding : StrandPool.Member, WaterJet.ISurface
    {
        private VisibleSurface face;
        private CanvasStore.StrandSlot slot;
        private readonly float side, contactRadius;
        private N3 offset;
        internal Binding(VisibleSurface face, CanvasStore.StrandSlot slot, float side, float radius)
        { this.face = face; this.slot = slot; this.side = side; contactRadius = radius; }
        internal object MeshIdentity => face.MeshIdentity;
        public object SurfaceKey => face.WaterSurfaceKey;
        public bool Retained => Pool == StrandPool.Phase.Bead;

        public bool Slide(float distance, ref N3 position, ref N3 normal)
        {
            if (Pool == StrandPool.Phase.Flowing)
            {
                if (distance == 0) distance = DefaultSlideSpeed * Time.deltaTime;
                distance *= SpeedScale;
            }
            else if (Pool == StrandPool.Phase.Bead) distance = 0;
            SlideDelta = default;
            if (!face.Read(out var center)) return false;
            var n = face.TriangleNormal() * side;
            if (n.sqrMagnitude > 0) normal = Direction(n);
            if (distance > 0)
            {
                var shift = StrandRegrowth.SurfaceVelocity(-N3.UnitY * distance, N3.Zero, normal, true);
                if (MeshIdentity != null)
                {
                    var previous = center;
                    face = face.Slide(center, ToWorld(shift), ref slot);
                    if (!face.Read(out center)) return false;
                    SlideDelta = ToParticle(center - previous);
                    n = face.TriangleNormal() * side;
                    if (n.sqrMagnitude > 0) normal = Direction(n);
                }
                else if (Pool == StrandPool.Phase.Flowing)
                {
                    // A map hit has only a transform. Keep the same tangent
                    // offset as pooled strand contacts on a map surface.
                    SlideDelta = shift;
                    offset += shift;
                }
            }
            position = ToParticle(center) + offset;
            StrandRuntime.WashSweep(position - SlideDelta, position, contactRadius);
            return true;
        }
    }

    // The native callback clears its one-step signal at the start of the
    // next batch. With no native particles there may be no empty batch.
    private static void ResetHit()
    {
        if (reportedHit && receiver != null) receiver._isHit = false;
        reportedHit = false;
    }

    private static void ReleaseJet()
    {
        ResetHit();
        emitter = null;
        if (hidden != null) hidden.enabled = true;
        hidden = null;
        jet = null;
        clear = null;
        hits.Clear();
    }

    internal static void Release()
    {
        scheduled = false;
        if (target == null && jet == null) return;
        ReleaseJet();
        nativeHits.Clear();
        StrandRuntime.SetGunTarget(null);
        receiver = null;
        target = null;
        foreach (var skin in bodies.Values) skin.Clear();
        bodies.Clear();
        WearSurfaces.ClearWaterHair();
        StrandCollision.ClearWaterAccessories();
        StrandCollision.Begin();
        if (StrandRuntime.ActiveCount == 0 || !Plugin.Enabled.Value || !StrandConfig.UseStrands.Value)
            StrandRenderer.Hide();
    }
}

internal static partial class StrandCollision
{
    internal static void WaterSurfacesReady() => collected = true;
}

internal sealed partial class VisibleSurface
{
    internal object WaterSurfaceKey => MeshIdentity ?? ground;
}
