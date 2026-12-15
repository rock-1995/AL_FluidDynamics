using AL.H;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Obi;
using UnityEngine;
using CameraDecals = AL.H.FFDecalProc;

namespace AL_FluidDynamics;

// Replace only camera-pour skin painting. The native collision callback still
// handles the original particle, wetness, clothing and static-stain behavior.
internal static class NativeSkinPaint
{
    private readonly record struct Hit(Vector3 Point, ObiColliderBase Owner);
    private struct Scope
    {
        internal ObiSolver Solver;
        internal ObiNativeContactList Contacts;
        internal List<Hit> Hits;
        internal bool Indexed;
    }
    private static readonly Stack<List<Hit>> buffers = new();
    private static Scope current;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecalCall(IntPtr self, IntPtr position, IntPtr direction, float size, ulong extra, float amount, IntPtr method);
    private static readonly DecalCall entry = Decal;
    private static DecalCall original;
    private static INativeDetour hook;

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(AL.H.Flow.ObiCollision), "OnCollision"),
            prefix: new HarmonyMethod(typeof(NativeSkinPaint), nameof(Begin)) { priority = Priority.Last },
            finalizer: new HarmonyMethod(typeof(NativeSkinPaint), nameof(End)));
        // Preserve the eight-byte Nullable<float> argument in the native ABI,
        // as in GameEmission. The installed Harmony bridge mis-boxes it.
        var field = typeof(CameraDecals).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Decale_", StringComparison.Ordinal));
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), entry, out original);
    }
    private static void Begin(AL.H.Flow.ObiCollision __instance, ObiNativeContactList __1, out Scope __state)
    {
        __state = current;
        var solver = __instance._solver;
        current = Plugin.ParticlesActive && TrailPhysics.IsCameraPour(solver)
            ? new() { Solver = solver, Contacts = __1, Hits = buffers.Count > 0 ? buffers.Pop() : new() } : default;
    }
    private static void End(Scope __state)
    {
        if (current.Hits != null) { current.Hits.Clear(); buffers.Push(current.Hits); }
        current = __state;
    }
    private static unsafe void Decal(IntPtr self, IntPtr position, IntPtr direction, float size, ulong extra, float amount, IntPtr method)
    {
        try { if (!Paint(*(Vector3*)position, amount)) return; }
        catch (Exception ex) { Plugin.Error("Native skin sphere", ex); }
        original(self, position, direction, size, extra, amount, method);
    }
    private static bool Paint(Vector3 pos, float amount)
    {
        if (current.Solver == null || current.Contacts == null) return true;
        var hits = current.Hits;
        if (!current.Indexed)
        {
            // Build once per native contact batch, only if it actually paints.
            // Reuse storage and avoid rescanning/transforming every contact for
            // every individual decal in a dense camera pour.
            var handles = ObiColliderWorld.GetInstance().colliderHandles;
            int handleCount = handles.Count;
            var matrix = current.Solver.transform.localToWorldMatrix;
            for (int i = 0, count = current.Contacts.count; i < count; i++)
            {
                var contact = current.Contacts[i];
                if ((uint)contact.bodyB < handleCount)
                    hits.Add(new(matrix.MultiplyPoint3x4((Vector3)contact.pointB), handles[contact.bodyB]?.owner));
            }
            hits.Sort((a, b) => a.Point.x.CompareTo(b.Point.x));
            current.Indexed = true;
        }
        ObiColliderBase owner = null;
        Vector3 point = pos;
        float best = float.PositiveInfinity;
        int lo = 0, hi = hits.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (hits[mid].Point.x < pos.x) lo = mid + 1; else hi = mid;
        }
        int left = lo - 1, right = lo;
        while (left >= 0 || right < hits.Count)
        {
            float a = left >= 0 ? pos.x - hits[left].Point.x : float.PositiveInfinity;
            float b = right < hits.Count ? hits[right].Point.x - pos.x : float.PositiveInfinity;
            float nearest = Math.Min(a, b);
            if (nearest * nearest >= best) break;
            var hit = a <= b ? hits[left--] : hits[right++];
            float distance = (hit.Point - pos).sqrMagnitude;
            if (distance >= best) continue;
            best = distance;
            point = hit.Point;
            owner = hit.Owner;
        }
        var person = CanvasStore.ContactPerson(owner);
        if (person == null) return true;
        var face = VisibleSurface.Bind(owner, point, float.PositiveInfinity);
        if (face != null && CanvasStore.Clothing(face.Renderer)) return true;
        CanvasStore.PaintSkin(person, point, amount, false);
        return false;
    }
}
