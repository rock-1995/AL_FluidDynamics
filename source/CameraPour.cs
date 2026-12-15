using System.Reflection;
using System.Runtime.InteropServices;
using AL.H;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Obi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

// Keep AL's input, aim and release handling. Replace only the asynchronous
// spray loop while the new strand mode is active.
internal static class CameraPour
{
    // Same Windows x64 signature as HScene.OnEnd (UniTask + CancellationToken).
    private static readonly NativeHBoundary.EndCall shootEntry = Shoot;
    private static NativeHBoundary.EndCall original;
    private static INativeDetour hook;
    internal readonly record struct Pose(Vector3 Origin, Vector3 Eye, Quaternion Rotation);
    // A manager is reused across pours. Old fluid can survive an entire scene,
    // so a shot stores just this session number, never a reference to the rig.
    private static int session;
    private static FluidFlowManager current;
    private static Transform nozzle;
    internal static bool Active(int id) => id == session && current != null;
    private static readonly Dictionary<IntPtr,
        (ObiFluidRenderingPass Surface, ObiFluidRenderingPass Flight)> sources = new();

    internal static void Install(Harmony harmony)
    {
        var field = typeof(FluidFlowManager).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Shoot_", StringComparison.Ordinal));
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), shootEntry, out original);
        harmony.Patch(AccessTools.Method(typeof(FluidFlowManager), nameof(FluidFlowManager.Stop)),
            prefix: new HarmonyMethod(typeof(CameraPour), nameof(End)));
        harmony.Patch(AccessTools.Method(typeof(FluidFlowManager), nameof(FluidFlowManager.Setup)),
            prefix: new HarmonyMethod(typeof(CameraPour), nameof(Begin)));
        harmony.Patch(AccessTools.Method(typeof(ObiEmitter), nameof(ObiEmitter.OnDestroy)),
            prefix: new HarmonyMethod(typeof(CameraPour), nameof(Destroy)));
    }

    private static void End(FluidFlowManager __instance)
    {
        if (current != __instance) return;
        current = null;
        nozzle = null;
    }

    internal static Pose Sample()
    {
        // The H prefab's emitter disk sits past and below the visible tip.
        // Its model is a separate, tilted child with its axis along local Z.
        // Use the rendered endpoint, preserving the configured nozzle offset.
        var model = current._renderer;
        var origin = nozzle.position;
        if (model != null && model.enabled && model.gameObject.activeInHierarchy)
        {
            var bounds = model.localBounds;
            origin = model.transform.TransformPoint(bounds.center + Vector3.forward * bounds.extents.z);
        }
        return new(origin + nozzle.TransformVector(Plugin.GameOffset), current.transform.position, nozzle.rotation);
    }

    // The existing FF manager owns the subscription to the motion controller.
    // Feed the same entry point as its Obi emitter, at actual packet creation.
    internal static void Emitted(int id, int index)
    {
        if (!Active(id)) return;
        try { current.OnEmit(current._emitter, index); }
        catch (Exception ex) { Plugin.Error("Native camera emission", ex); }
    }

    internal static void Impact(int id, PersonState person, Vector3 point)
    {
        if (Active(id)) NativePourContact.Dispatch(current, person, point);
    }

    private static IntPtr Shoot(IntPtr result, IntPtr owner, IntPtr token, IntPtr method)
    {
        if (!StrandRuntime.Enabled || !Plugin.IncludeGameFlows.Value) return original(result, owner, token, method);
        // The native input handler owns _cts, release and Shooted. It invokes
        // Shoot once per press. Replace only the continuous particle loop.
        Marshal.WriteInt64(result, 0, 0);
        Marshal.WriteInt64(result, 8, 0);
        try
        {
            var manager = new FluidFlowManager(owner);
            var emitter = manager._emitter;
            emitter.speed = 0;
            if (Plugin.GameAmount.Value > 0)
            {
                StrandRuntime.SelectMode();
                nozzle = emitter.GetComponentInChildren<ObiEmitterShape>(true)?.transform ?? emitter.transform;
                StrandRuntime.Pour(owner, session, Sample());
            }
        }
        catch (Exception ex) { Plugin.Error("Camera strand", ex); }
        return result;
    }

    internal static bool NativeFlight(ObiFluidSurfaceMesher mesher) =>
        mesher != null && sources.ContainsKey(mesher.Pointer);

    internal static ObiFluidRenderingPass SurfacePass(ObiFluidSurfaceMesher mesher) =>
        mesher != null && sources.TryGetValue(mesher.Pointer, out var source) ? source.Surface : mesher?.pass;

    private static void Begin(FluidFlowManager __instance)
    {
        current = __instance;
        session++;
        try
        {
            var mesher = __instance._emitter?.GetComponent<ObiFluidSurfaceMesher>();
            if (mesher == null || mesher.pass == null || NativeFlight(mesher)) return;
            var surface = mesher.pass;
            // A pass can be shared with ordinary H emitters. Give camera flight
            // an independent native pass so their appearance settings cannot
            // change it. This creates no emitter, particles or physics solver.
            var flight = SlimeMaterial.CopyNativePass(surface);
            sources.Add(mesher.Pointer, (surface, flight));
            bool enabled = mesher.enabled;
            mesher.enabled = false;
            mesher.pass = flight;
            mesher.enabled = enabled;
        }
        catch (Exception ex) { Plugin.Error("Camera pour native appearance", ex); }
    }

    private static void Destroy(ObiEmitter __instance)
    {
        var mesher = __instance.GetComponent<ObiFluidSurfaceMesher>();
        if (mesher == null || !sources.Remove(mesher.Pointer, out var source)) return;
        mesher.enabled = false;
        mesher.pass = source.Surface;
        source.Flight.DisposeOfFluidMaterial();
        Object.Destroy(source.Flight);
    }
}
