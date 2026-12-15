using System.Reflection;
using System.Runtime.InteropServices;
using AL.H;
using AL.H.List;
using BepInEx.Unity.IL2CPP.Hook;
using Character;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Infos = Il2CppSystem.Collections.Generic.Dictionary<int, AL.H.List.SiruObiInfo>;

namespace AL_FluidDynamics;

// Setup normally returns even an unchanged emitter to the pool. Once that
// emitter has been loaded, this unloads Obi buffers during the preparation
// animation and rebuilds them at the next Play. Retain the current idle group;
// a shared residual solver can also keep used idle recipes until H teardown.
internal static class PreparationReuse
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SetupCall(IntPtr fluid, IntPtr infos, IntPtr human, ulong sex, IntPtr method);
    private static readonly SetupCall Entry = Setup;
    private static SetupCall original;
    private static INativeDetour hook;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ActionSetupCall(IntPtr ctrl, IntPtr attackers, IntPtr receivers, IntPtr assetInfo, int reversePostureIndex, IntPtr item, IntPtr method);
    private static readonly ActionSetupCall ActionEntry = SetupAction;
    private static ActionSetupCall originalAction;
    private static INativeDetour actionHook;
    private sealed class Batch
    {
        internal ObiFluid Fluid;
        internal List<(Human Human, FluidCtrl Group)> Pending;
        internal readonly HashSet<IntPtr> Requested = new();
    }
    private static Batch batch;

    private readonly record struct AssetKey(string Bundle, string Asset, string Manifest)
    {
        internal AssetKey(AssetBundleInfo value) : this(value.Bundle, value.Asset, value.Manifest) { }
    }
    private readonly record struct Recipe(string Parent, bool Urine, string Pattern, IntPtr Parameters,
        AssetKey Blueprint, AssetKey Collision, float Lifespan, float RandomVelocity, float ShapeRadius, float ParticleRadius)
    {
        internal Recipe(EmitterTargetInfo target, SetupInfo setup, string pattern, IntPtr parameters)
            : this(target.Parent, target.Urine, pattern, parameters, new(setup.EmitterInfo), new(setup.CollisionInfo),
                setup.Lifespan, setup.RandomVelocity, setup.ShapeRadius, setup.ParticleRadius) { }
    }
    private readonly record struct Slot(ObiEmitterCtrl Ctrl, Transform Anchor, Recipe Recipe);
    private readonly record struct Prepared(FluidCtrl Group, IntPtr Fluid, Human Human, IntPtr Scene, IntPtr Pool, Slot[] Slots);
    private static readonly Dictionary<IntPtr, Prepared> prepared = new();
    // One idle group per effective physical recipe and character. Only groups
    // sharing an already loaded residual-leak solver enter this scene-local list.
    private static readonly List<Prepared> retained = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(FluidCtrl), nameof(FluidCtrl.Dispose)),
            prefix: new HarmonyMethod(typeof(PreparationReuse), nameof(Forget)));
        harmony.Patch(AccessTools.Method(typeof(ObiFluid), nameof(ObiFluid.ReleaseAll)),
            prefix: new HarmonyMethod(typeof(PreparationReuse), nameof(Releasing)));
        var field = typeof(ObiFluid).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Setup_", StringComparison.Ordinal));
        // Nullable<int> is an eight-byte value in the Windows x64 ABI. Keep the
        // original bits when falling through, as with the existing Play hook.
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), Entry, out original);
        field = typeof(ObiCtrl).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Setup_", StringComparison.Ordinal));
        actionHook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), ActionEntry, out originalAction);
    }
    private static void Forget(FluidCtrl __instance) => prepared.Remove(__instance.Pointer);

    private static void SetupAction(IntPtr ctrl, IntPtr attackers, IntPtr receivers, IntPtr assetInfo, int reversePostureIndex, IntPtr item, IntPtr method)
    {
        var previous = batch;
        var current = Plugin.ParticlesActive ? new Batch { Fluid = new ObiCtrl(ctrl)._obiFluid } : null;
        batch = current;
        try { originalAction(ctrl, attackers, receivers, assetInfo, reversePostureIndex, item, method); }
        finally
        {
            batch = previous;
            if (current?.Pending != null)
                foreach (var pending in current.Pending)
                    try { pending.Group.Dispose(); }
                    catch (Exception ex) { Plugin.Error("Unused preparation disposal", ex); }
            if (current != null) ReleaseRetained(current.Fluid, current.Requested);
        }
    }

    private static void Releasing(ObiFluid __instance)
    {
        if (batch?.Fluid?.Pointer == __instance.Pointer && batch.Pending == null)
        {
            // ObiCtrl.Setup starts with ReleaseAll. Hold only its character
            // groups until the following Setup calls decide what is compatible.
            // Keep the dictionary itself and let native ReleaseAll process its
            // separate item-effect list normally.
            batch.Pending = new();
            foreach (var pair in __instance._objFluidCtrls) batch.Pending.Add((pair.Key, pair.Value));
            __instance._objFluidCtrls.Clear();
        }
        else
        {
            ReleaseRetained(__instance, null);
            foreach (var pair in __instance._objFluidCtrls) prepared.Remove(pair.Value.Pointer);
        }
    }

    private static IntPtr Setup(IntPtr pointer, IntPtr infoPointer, IntPtr humanPointer, ulong sex, IntPtr method)
    {
        ObiFluid fluid = null;
        Infos infos = null;
        Human human = null;
        Il2CppReferenceArray<EmitterTargetInfo> targets = null;
        try
        {
            if (Plugin.ParticlesActive && humanPointer != IntPtr.Zero)
            {
                fluid = new(pointer); human = new(humanPointer);
                infos = infoPointer == IntPtr.Zero ? null : new(infoPointer);
                if (batch?.Fluid?.Pointer == pointer) batch.Requested.Add(humanPointer);
                if (batch?.Fluid?.Pointer == pointer && batch.Pending != null)
                {
                    int pending = batch.Pending.FindIndex(p => p.Human.Pointer == humanPointer);
                    if (pending >= 0)
                    {
                        fluid._objFluidCtrls[human] = batch.Pending[pending].Group;
                        batch.Pending.RemoveAt(pending);
                    }
                }
                int kind = (sex & 0xff) != 0 ? (int)(sex >> 32) : human.FileParam.sex;
                if (fluid._infoTable != null && fluid._infoTable.TryGetValue(kind, out targets))
                {
                    fluid._objFluidCtrls.TryGetValue(human, out var group);
                    if (group != null && prepared.TryGetValue(group.Pointer, out var previous) && Reuse(fluid, human, infos, targets, previous))
                        return group.Pointer;
                    if (batch?.Fluid?.Pointer == pointer)
                    {
                        for (int i = 0; i < retained.Count; i++)
                        {
                            var saved = retained[i];
                            if (saved.Fluid != pointer || saved.Human.Pointer != humanPointer || !Reuse(fluid, human, infos, targets, saved)) continue;
                            retained.RemoveAt(i);
                            if (group != null && !Retain(fluid, human, group)) group.Dispose();
                            fluid._objFluidCtrls[human] = saved.Group;
                            foreach (var ctrl in saved.Group.Ctrls) ctrl?.OnFixedUpdate();
                            return saved.Group.Pointer;
                        }
                        if (group != null) Retain(fluid, human, group);
                    }
                }
            }
        }
        catch (Exception ex) { Plugin.Error("Native preparation reuse", ex); targets = null; }

        var result = original(pointer, infoPointer, humanPointer, sex, method);
        try
        {
            if (result != IntPtr.Zero && targets != null)
            {
                var group = new FluidCtrl(result);
                var ctrls = group.Ctrls;
                if (ctrls != null && ctrls.Length == targets.Length)
                {
                    var slots = new Slot[ctrls.Length];
                    for (int i = 0; i < slots.Length; i++)
                        slots[i] = new(ctrls[i], ctrls[i]?._parent, ReadRecipe(fluid, infos, targets[i], i, out _, out _));
                    prepared[result] = new(group, pointer, human, fluid._scene?.Pointer ?? IntPtr.Zero, fluid._poolManager.Pointer, slots);
                }
            }
        }
        catch (Exception ex) { Plugin.Error("Native preparation capture", ex); }
        return result;
    }

    private static bool Retain(ObiFluid fluid, Human human, FluidCtrl group)
    {
        if (!prepared.TryGetValue(group.Pointer, out var state)) return false;
        bool loaded = false;
        foreach (var slot in state.Slots)
        {
            var ctrl = slot.Ctrl;
            if (ctrl == null) continue;
            if (ctrl._parent == null || ctrl._cancellation != null) return false;
            var emitters = ctrl._emitterInfos;
            if (emitters == null) continue;
            foreach (var info in emitters)
            {
                var emitter = info.Emitter;
                if (ctrl._kind != 0 || emitter == null || emitter.activeParticleCount != 0) return false;
                if (!emitter.isLoaded) continue;
                if (!PhysicalDrips.KeepsLoaded(emitter.solver)) return false;
                loaded = true;
            }
        }
        if (!loaded) return false;
        foreach (var slot in state.Slots) slot.Ctrl?.Stop();
        for (int i = retained.Count - 1; i >= 0; i--)
        {
            var other = retained[i];
            if (other.Fluid != state.Fluid || other.Human.Pointer != human.Pointer || other.Scene != state.Scene ||
                other.Pool != state.Pool || other.Slots.Length != state.Slots.Length ||
                !other.Slots.Select(s => s.Recipe).SequenceEqual(state.Slots.Select(s => s.Recipe))) continue;
            retained.RemoveAt(i);
            other.Group.Dispose();
        }
        retained.Add(state);
        fluid._objFluidCtrls.Remove(human);
        return true;
    }

    private static void ReleaseRetained(ObiFluid fluid, HashSet<IntPtr> requested)
    {
        for (int i = retained.Count - 1; i >= 0; i--)
        {
            var saved = retained[i];
            if (saved.Fluid != fluid.Pointer) continue;
            if (requested != null && requested.Contains(saved.Human.Pointer) && saved.Pool == fluid._poolManager.Pointer &&
                saved.Scene == (fluid._scene?.Pointer ?? IntPtr.Zero) && saved.Slots.All(s => s.Ctrl == null || s.Ctrl._parent != null)) continue;
            retained.RemoveAt(i);
            saved.Group.Dispose();
        }
    }

    internal static void Clear()
    {
        while (retained.Count > 0)
        {
            var saved = retained[^1];
            retained.RemoveAt(retained.Count - 1);
            saved.Group.Dispose();
        }
        prepared.Clear();
    }

    private static Recipe ReadRecipe(ObiFluid fluid, Infos infos, EmitterTargetInfo target, int index, out Vector3 position, out Quaternion rotation)
    {
        SiruObiInfo info = null;
        infos?.TryGetValue(index, out info);
        var setup = info == null ? target.SetupInfo : info.Info.Param.SetupInfo;
        string pattern = info?.Info.Param.EmitterPtn.Asset;
        IntPtr parameters = IntPtr.Zero;
        if (!string.IsNullOrEmpty(pattern) && fluid._scene.ResourceData.EmitterParameterInfoTable.TryGetValue(pattern, out var values))
            parameters = values.Pointer;
        position = info == null ? target.Pos : info.Info.OffsetPos.Value;
        rotation = Quaternion.Euler(info == null ? target.Rot : info.Info.OffsetRot.Value);
        return new(target, setup, pattern, parameters);
    }

    private static bool Reuse(ObiFluid fluid, Human human, Infos infos, Il2CppReferenceArray<EmitterTargetInfo> targets, Prepared previous)
    {
        var ctrls = previous.Group.Ctrls;
        if (previous.Scene != (fluid._scene?.Pointer ?? IntPtr.Zero) || previous.Pool != fluid._poolManager.Pointer ||
            ctrls == null || ctrls.Length != targets.Length || ctrls.Length != previous.Slots.Length) return false;
        var positions = new Vector3[targets.Length];
        var rotations = new Quaternion[targets.Length];
        var names = new Il2CppStringArray(targets.Length);
        for (int i = 0; i < targets.Length; i++)
        {
            var slot = previous.Slots[i];
            if (ReadRecipe(fluid, infos, targets[i], i, out positions[i], out rotations[i]) != slot.Recipe ||
                ctrls[i]?.Pointer != slot.Ctrl?.Pointer) return false;
            names[i] = targets[i].Parent;
            var ctrl = slot.Ctrl;
            if (ctrl == null) continue;
            if (ctrl._parent == null || ctrl._parent != slot.Anchor || ctrl._cancellation != null) return false;
            var emitters = ctrl._emitterInfos;
            // Only the ordinary fluid pool belongs to this optimization.
            if (ctrl._kind != 0 && emitters?.Length > 0) return false;
            if (emitters != null)
                foreach (var emitter in emitters)
                    if (emitter.Emitter == null || emitter.Emitter.activeParticleCount != 0) return false;
        }
        // Use the same native bone lookup as Setup, including its matching
        // rules. A replaced skeleton or a newly available binding must rebuild.
        var bindings = new ObiFluid.LocalizeData(human.Body.GetBodyBone(), new Il2CppSystem.ReadOnlySpan<string>(names)).Pairs;
        for (int i = 0; i < ctrls.Length; i++)
        {
            var parent = bindings[i].Transform;
            if (ctrls[i] == null ? parent != null : ctrls[i]._parent.parent != parent) return false;
        }
        for (int i = 0; i < ctrls.Length; i++)
        {
            var ctrl = ctrls[i];
            if (ctrl == null) continue;
            ctrl.Stop();
            ctrl._parent.SetLocalPositionAndRotation(positions[i], rotations[i]);
        }
        previous.Group.Infos = infos;
        return true;
    }
}
