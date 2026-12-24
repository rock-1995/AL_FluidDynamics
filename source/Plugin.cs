using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;

namespace AL_FluidDynamics;

[BepInPlugin(Id, "AL Fluid Dynamics", Version)]
[BepInDependency(PregnancyResidual.PluginId, BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BasePlugin
{
    // Keep the original plugin ID for saved settings and dependent plugins.
    public const string Id = "local.al.fluidcontinuity";
    private const string Version = "0.1.80";
    internal static ManualLogSource Logger = null!;
    internal static ConfigEntry<bool> Enabled = null!, Preserve = null!, Physics = null!, Leak = null!, Arousal = null!, Debug = null!;
    internal static ConfigEntry<float> Evaporation = null!, LeakMin = null!, LeakMax = null!, LeakChance = null!, ClothWet = null!, ClothTransparency = null!, Threshold = null!, ArousalInterval = null!;
    internal static ConfigEntry<int> NativeMaxParticles;
    internal static ConfigEntry<bool> ScaleByPregnancyResidual, ShareLeakageLimit;
    internal static ConfigEntry<bool> IncludeGameFlows, HairFlow;
    internal static ConfigEntry<float> HairOpacity, BodyTrailWidth, HairPaintRadius, SkinPaintRadius;
    internal static ConfigEntry<bool> KeepObiCollisions;
    internal static float BodyBrushScale => BodyTrailWidth.Value * .01f;
    internal static ConfigEntry<int> GameMaxParticles;
    internal static ConfigEntry<float> GameAmount, GameSpeed, GameLifetime, GameOffsetX, GameOffsetY, GameOffsetZ;
    internal static ConfigEntry<float> GroundLifetime, DripLifetime, NativeAmount, NativeSpeed, DripOffsetX, DripOffsetY, DripOffsetZ;
    internal static Vector3 DripOffset => new(DripOffsetX.Value, DripOffsetY.Value, DripOffsetZ.Value);
    internal static Vector3 GameOffset => new(GameOffsetX.Value, GameOffsetY.Value, GameOffsetZ.Value);
    internal static bool Active => Enabled.Value && !Runtime.Clearing && !MassageScope.Active;
    internal static bool ParticlesActive => Active && NativeSlime.Normal;
    internal static bool Keep => Active && Preserve.Value;
    public override void Load()
    {
        Logger = Log;
        Settings.Configure(Config);
        var harmony = new Harmony(Id);
        StaticStains.Install(Config, harmony);
        SlimeMaterial.Configure(Config);
        bool save = Config.SaveOnConfigSet;
        Config.SaveOnConfigSet = false;
        try { StrandRenderer.Configure(Config); Config.Save(); }
        finally { Config.SaveOnConfigSet = save; }
        StrandOptics.Install(harmony);
        harmony.Patch(AccessTools.Method(typeof(Obi.ObiFluidRenderingPass), "UpdateFluidMaterial"),
            postfix: new HarmonyMethod(typeof(SlimeMaterial), nameof(SlimeMaterial.MaterialRebuilt)));
        CameraPour.Install(harmony);
        TrailPhysics.Install(Config, harmony);
        EmissionVariation.Install(Config, harmony);
        ParticleBudget.Install(harmony);
        MassageScope.Install(harmony);
        WaterGunStream.Install(harmony);
        NativeHBoundary.Install();
        GameEmission.Install();
        PreparationReuse.Install(harmony);
        Patches.Install(harmony);
        ObiCollisionMode.Install(harmony);
        WorldBodyCollisions.Install(harmony);
        NativeSkinPaint.Install(harmony);
        // A later onBeforeRender subscriber may still reposition the whole rig.
        // Sample after all subscribers, before skinning, even on frames without a camera.
        harmony.Patch(AccessTools.Method(typeof(Application), "InvokeOnBeforeRender"),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(DrawLiquid)));
        AddComponent<Runner>();
        Log.LogInfo("AL Fluid Dynamics " + Version + " loaded.");
    }
    private static void DrawLiquid()
    {
        try { StrandRuntime.BeforeRender(); } catch (Exception e) { Error("Strand simulation", e); }
        try { WaterGunStream.BeforeRender(); }
        catch (Exception e) { WaterGunStream.Release(); Error("Water gun simulation", e); }
        try { AdhesionSolver.Draw(); } catch (Exception e) { Error("Adhesion display", e); }
        try { CanvasStore.DrawGun(); } catch (Exception e) { Error("Water gun wash", e); }
    }

    internal static void Trace(string message) { if (Debug.Value) Logger.LogInfo(message); }
    internal static readonly HashSet<string> Warnings = new();
    internal static void Error(string context, Exception ex) { if (Warnings.Add(context)) Logger.LogError(context + ": " + ex); }
}

public sealed class Runner : MonoBehaviour
{
    public Runner(IntPtr ptr) : base(ptr) { }
    private void Awake() { Runtime.Root = transform; }
    private void LateUpdate() { try { Runtime.Tick(); } catch (Exception ex) { Plugin.Error("Runtime", ex); } }
    private void OnDestroy() { WaterGunStream.Release(); Runtime.Clear("plugin shutdown"); }
}
