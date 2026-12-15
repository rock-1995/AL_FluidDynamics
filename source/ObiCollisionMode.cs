using AL.H;
using HarmonyLib;
using Character;
using UnityEngine;
using Obi;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP.Hook;

namespace AL_FluidDynamics;

// Override only the native per-action activation policy. Native mesh updates,
// emitter scheduling and controller disposal retain their original lifetimes.
internal static class ObiCollisionMode
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ConstructorCall(IntPtr instance, IntPtr scene, IntPtr human, IntPtr animator, IntPtr method);
    private static readonly ConstructorCall ConstructorEntry = Constructing;
    private static ConstructorCall originalConstructor;
    private static INativeDetour constructorHook;
    private static readonly HashSet<IntPtr> forced = new();
    private static readonly Dictionary<IntPtr, Human> owners = new();
    private static readonly HashSet<ObiColliderBase> pending = new();
    private static readonly List<ObiColliderBase> finished = new();
    internal static bool AlwaysOn => Plugin.Active && Plugin.KeepObiCollisions.Value;

    internal static void Install(Harmony harmony)
    {
        // Harmony's IL2CPP constructor backend falls back to the managed wrapper
        // here. Native HActor creation bypasses that wrapper: hook the actual entry.
        var field = typeof(CollisionCtrl).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr__ctor_", StringComparison.Ordinal));
        constructorHook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)),
            ConstructorEntry, out originalConstructor);
        harmony.Patch(AccessTools.Method(typeof(CollisionCtrl), nameof(CollisionCtrl.OnUpdate)),
            prefix: new HarmonyMethod(typeof(ObiCollisionMode), nameof(BeforeUpdate)));
        harmony.Patch(AccessTools.Method(typeof(CollisionCtrl), nameof(CollisionCtrl.Dispose)),
            prefix: new HarmonyMethod(typeof(ObiCollisionMode), nameof(Disposing)));
        harmony.Patch(AccessTools.Method(typeof(ObiColliderBase), nameof(ObiColliderBase.OnEnable)),
            postfix: new HarmonyMethod(typeof(ObiCollisionMode), nameof(Enabled)));
        harmony.Patch(AccessTools.Method(typeof(ObiColliderBase), nameof(ObiColliderBase.OnDisable)),
            postfix: new HarmonyMethod(typeof(ObiCollisionMode), nameof(Disabled)));
    }

    private static void Enabled(ObiColliderBase __instance)
    {
        // Obi defers removing a live handle. If re-enabled before that removal
        // is flushed, AddCollider sees the old valid handle and skips creating
        // its tracker. Retry only these character colliders after the flush.
        if (Plugin.Active && __instance.Tracker == null &&
            (__instance.TryCast<AL.ALObiCollider>() != null || WearSurfaces.OwnsHairCollider(__instance)))
            pending.Add(__instance);
    }
    private static void Disabled(ObiColliderBase __instance) => pending.Remove(__instance);
    internal static void Tick()
    {
        if (!Plugin.Active) { pending.Clear(); return; }
        if (pending.Count == 0) return;
        finished.Clear();
        foreach (var collider in pending)
        {
            if (collider == null || !collider.isActiveAndEnabled || collider.Tracker != null)
            { finished.Add(collider); continue; }
            if (collider.Handle != null && collider.Handle.isValid) continue;
            collider.AddCollider();
            if (collider.Tracker != null) finished.Add(collider);
        }
        foreach (var collider in finished) pending.Remove(collider);
    }

    private static bool BeforeUpdate(CollisionCtrl __instance)
    {
        if (Plugin.Active && owners.TryGetValue(__instance.Pointer, out var human) && !Runtime.Shown(human))
        {
            forced.Remove(__instance.Pointer);
            __instance.Visible(false);
            return false;
        }
        if (!AlwaysOn)
        {
            // Let this same native update reapply its current action's part mask.
            forced.Remove(__instance.Pointer);
            return true;
        }
        if (forced.Add(__instance.Pointer) || !__instance._isActive)
            __instance.ForceSet(true);
        return false;
    }

    internal static bool NativeOwns(Human human) => owners.Values.Any(owner => owner.Pointer == human.Pointer);
    private static void Constructing(IntPtr instance, IntPtr scene, IntPtr humanPointer, IntPtr animator, IntPtr method)
    {
        var human = new Human(humanPointer);
        try { Creating(human); }
        catch (Exception ex) { Plugin.Error("H collision ownership release", ex); }
        originalConstructor(instance, scene, humanPointer, animator, method);
        Created(new CollisionCtrl(instance), human);
    }
    private static void Creating(Human human) => WorldBodyCollisions.Release(human);
    private static void Created(CollisionCtrl __instance, Human human) => owners[__instance.Pointer] = human;
    private static void Disposing(CollisionCtrl __instance)
    {
        forced.Remove(__instance.Pointer);
        owners.Remove(__instance.Pointer);
    }
}
