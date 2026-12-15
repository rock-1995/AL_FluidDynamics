using Character;
using HarmonyLib;
using Obi;
using UnityEngine;

namespace AL_FluidDynamics;

// Outside H there is no CollisionCtrl to activate and publish the character's
// liquid meshes. Own only these native hit objects; H keeps its own controller.
internal static class WorldBodyCollisions
{
    private sealed class Part
    {
        internal CmpHit.HitComponents Native;
        internal readonly ObiMeshRefit Mesh = new();
        internal bool Active, Enabled, ForceUpdate;
        internal Part(CmpHit.HitComponents part)
        {
            Native = part;
            Active = part.obj.activeSelf;
            Enabled = part.obiCollider.enabled;
            ForceUpdate = part.skinnedCollisionHelper.ForceUpdate;
        }
        internal void Show(bool shown)
        {
            var p = Native;
            if (p.obj == null || p.obiCollider == null || p.skinnedCollisionHelper == null) return;
            // Skin once at the collision-world boundary, after whichever writer
            // owns the current skeleton, including a disabled Animator in MMD.
            p.skinnedCollisionHelper.ForceUpdate = false;
            if (p.obj.activeSelf != shown) p.obj.SetActive(shown);
            if (p.obiCollider.enabled != shown) p.obiCollider.enabled = shown;
        }
        internal void Restore()
        {
            var p = Native;
            if (p.skinnedCollisionHelper != null) p.skinnedCollisionHelper.ForceUpdate = ForceUpdate;
            if (p.obiCollider != null) p.obiCollider.enabled = Enabled;
            if (p.obj != null) p.obj.SetActive(Active);
        }
    }
    private sealed class Body
    {
        internal Human Human;
        internal CmpHit Hit;
        internal bool RootActive;
        internal readonly List<Part> Parts = new();
        internal Body(Human human, CmpHit hit)
        {
            Human = human; Hit = hit; RootActive = hit.gameObject.activeSelf;
            foreach (var part in hit.objList)
                if (part?.obj != null && part.obiCollider != null && part.skinnedCollisionHelper != null)
                    Parts.Add(new Part(part));
        }
        internal void Show(bool shown)
        {
            if (Hit == null) return;
            if (shown && !Hit.gameObject.activeSelf) Hit.gameObject.SetActive(true);
            foreach (var part in Parts) part.Show(shown);
        }
        internal void Restore()
        {
            foreach (var part in Parts) part.Restore();
            if (Hit != null) Hit.gameObject.SetActive(RootActive);
        }
    }
    private static readonly Dictionary<IntPtr, Body> bodies = new();
    private static readonly List<IntPtr> removed = new();
    private static readonly List<ObiColliderHandle> readers = new();
    internal static bool Owns(Human human) => bodies.ContainsKey(human.Pointer);
    private static bool Eligible(Human human) => ObiCollisionMode.AlwaysOn && !Runtime.Transitioning &&
        Runtime.Alive(human) && !human.IsReloading && !ObiCollisionMode.NativeOwns(human);

    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.Method(typeof(ObiColliderWorld), nameof(ObiColliderWorld.UpdateWorld)),
        prefix: new HarmonyMethod(typeof(WorldBodyCollisions), nameof(BeforeWorldUpdate)) {
            priority = Priority.First, after = new[] { PregnancyResidual.PluginId }
        });

    internal static void Observe(Human human)
    {
        if (!Eligible(human)) { Release(human); return; }
        var hit = human.Body?.GetChaHitCtrl();
        if (bodies.TryGetValue(human.Pointer, out var body) && body.Hit != hit)
        { Release(human); body = null; }
        if (body == null && Runtime.Shown(human))
        {
            // Low-detail/daytime characters may not have loaded the native hit
            // prefab yet. HumanBody owns this resource and releases it on reload.
            if (hit == null)
            {
                human.Body?.LoadHitObject(human.Transform);
                hit = human.Body?.GetChaHitCtrl();
            }
            if (hit?.objList == null) return;
            CharacterVisibility.Observe(human);
            bodies.Add(human.Pointer, body = new Body(human, hit));
        }
        body?.Show(Runtime.Shown(human));
    }

    internal static void Tick()
    {
        removed.Clear();
        foreach (var (key, body) in bodies)
        {
            if (!Eligible(body.Human) || body.Hit == null || body.Human.Body?.GetChaHitCtrl() != body.Hit)
            { body.Restore(); removed.Add(key); }
            else body.Show(Runtime.Shown(body.Human));
        }
        foreach (var key in removed) bodies.Remove(key);
    }

    private static void BeforeWorldUpdate(ObiColliderWorld __instance)
    {
        // All solvers share this world. Native Update/FixedUpdate marks it dirty;
        // later solvers' LateUpdate calls return without doing the work again.
        // Pregnancy's preceding cache flush can also request a world update.
        if (!__instance.dirty) return;
        bool changed = false, reordered = false;
        try
        {
            Tick();
            foreach (var body in bodies.Values)
            {
                if (!Runtime.Shown(body.Human)) continue;
                foreach (var part in body.Parts)
                {
                    var p = part.Native;
                    if (p.obj == null || !p.obj.activeInHierarchy || p.skinnedCollisionHelper == null ||
                        p.obiCollider == null || !p.obiCollider.isActiveAndEnabled) continue;
                    var helper = p.skinnedCollisionHelper;
                    if (!helper._isInit && !helper.Init()) continue;
                    helper.UpdateCollisionMesh(false);
                    var collider = p.obiCollider;
                    if (collider.Tracker == null && (collider.Handle == null || !collider.Handle.isValid)) collider.AddCollider();
                    var tracker = collider.Tracker?.TryCast<ObiMeshShapeTracker>();
                    // A newly enabled tracker can exist before its world handle
                    // is assigned an index by the native FlushHandleBuffers below.
                    if (tracker == null || collider.Handle == null || !collider.Handle.isValid) continue;
                    if (part.Mesh.Update(__instance, tracker, helper, ref reordered))
                    {
                        changed = true;
                        __instance.MarkColliderAsNeedingUpdate(collider.Handle);
                    }
                }
            }
        }
        catch (Exception ex) { Plugin.Error("World body collision", ex); }
        finally
        {
            // Only a genuine mesh/topology replacement can compact the global
            // table. Ordinary animation refits the existing buffers in place.
            try
            {
                if (reordered)
                {
                    foreach (var handle in __instance.colliderHandles)
                        if (handle?.owner?.Tracker?.TryCast<ObiMeshShapeTracker>() != null) readers.Add(handle);
                    foreach (var handle in readers) __instance.MarkColliderAsNeedingUpdate(handle);
                }
                if (changed || reordered) __instance.SetDirty();
            }
            catch (Exception ex) { Plugin.Error("World collision mesh indices", ex); }
            finally { readers.Clear(); }
        }
    }

    internal static void Release(Human human)
    {
        if (human != null && bodies.Remove(human.Pointer, out var body)) body.Restore();
    }
    internal static void Clear()
    {
        foreach (var body in bodies.Values) body.Restore();
        bodies.Clear();
    }
}
