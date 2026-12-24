using Character;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace AL_FluidDynamics;

internal static partial class StrandCollision
{
    private readonly record struct Surface(Renderer Renderer, PersonState Person, bool Cloth,
        WearSurfaces.Target Hair, Vector3 Min, Vector3 Max, CanvasStore.StrandSlot Slot);

    private static readonly List<Surface> surfaces = new();
    private static readonly HashSet<IntPtr> seen = new();
    private static readonly Dictionary<PersonState, bool> availability = new();
    private static readonly Dictionary<(PersonState, int), Vector3> leakRoots = new();
    private static readonly Dictionary<PersonState, (Vector3 inside, Vector3 axis, Vector3? palms)> mouths = new();
    private static readonly Dictionary<PersonState, OralSurfaces> oralMeshes = new();
    private static Il2CppStructArray<RaycastHit> worldHits;
    private static bool collected;

    // A frame containing only pinned points needs no renderer or physics queries.
    internal static void Begin()
    {
        collected = false;
        surfaces.Clear();
        seen.Clear();
        availability.Clear();
        leakRoots.Clear();
        mouths.Clear();
        oralMeshes.Clear();
        nearBodies.Clear();
    }

    internal static void Clear()
    {
        Begin();
        bodyCache.Clear();
        ClearAccessories();
        worldHits = null;
    }

    internal static bool Available(PersonState person) =>
        !person.InWater && Runtime.Shown(person.Human) && !person.Human.IsReloading;

    // Skin, clothes, hair and accessories are collected in one synchronous
    // pass. Read the native character state only once for all of them.
    internal static bool Collectible(PersonState person)
    {
        if (!availability.TryGetValue(person, out bool shown))
            availability[person] = shown = Available(person);
        return shown;
    }

    internal static void Add(Renderer renderer, PersonState person, bool cloth,
        WearSurfaces.Target hair = null, CanvasStore.StrandSlot slot = default)
    {
        if (renderer == null || !seen.Add(renderer.Pointer) || !renderer.enabled ||
            renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
            renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return;
        var bounds = renderer.bounds;
        surfaces.Add(new(renderer, person, cloth, hair, bounds.min, bounds.max, slot));
    }

    private static void Collect()
    {
        if (collected) return;
        CanvasStore.CollectStrandSurfaces();
        CollectAccessorySurfaces();
        if (StrandConfig.HitHair.Value) WearSurfaces.CollectStrandSurfaces();
        collected = true;
    }

    // Both timed and native flows have the same physical outlet. Project the
    // recipe locator once per posed body, before applying user offsets.
    internal static Vector3 LeakRoot(PersonState person, int route, Vector3 origin)
    {
        if (leakRoots.TryGetValue((person, route), out var root)) return root;
        Collect();
        float best = float.PositiveInfinity;
        VisibleSurface nearest = null;
        foreach (var s in surfaces)
        {
            if (s.Person != person || !s.Slot.Body) continue;
            nearest = VisibleSurface.Closest(s.Renderer, origin, ref best) ?? nearest;
        }
        if (nearest == null || !nearest.Read(out root)) return origin;
        return leakRoots[(person, route)] = root;
    }

    // Both tongue variants exist in AL. VisibleSurface only uses the one
    // drawn for this expression. Reuse these renderers for the current pose.
    private readonly record struct OralSurfaces(Renderer Face, Renderer Teeth, Renderer Tongue, Renderer BodyTongue);

    private static OralSurfaces OralMeshes(PersonState person)
    {
        if (oralMeshes.TryGetValue(person, out var meshes)) return meshes;
        var human = person.Human;
        var face = human.Face;
        return oralMeshes[person] = new(face?.rendFace, face?.rendTooth,
            face?.rendTongueFace, human.Body?.rendTongueBody);
    }

    // Keep the source just inside the mouth. The local depth scales with
    // the head. SIRU_kuti is much farther back and points down through the jaw.
    internal static (Vector3 inside, Vector3 axis, Vector3? palms) Mouth(PersonState person, Vector3 fallback, bool posed)
    {
        if (posed && mouths.TryGetValue(person, out var pose)) return pose;
        var human = person.Human;
        var mouth = human.GetRefTransform(Table.RefObjKey.a_n_mouth);
        if (mouth == null) return (fallback, Vector3.down, null);
        var lip = mouth.position;
        var inside = mouth.TransformPoint(new Vector3(0, .01f, -.06f));
        if (!posed) return (inside, mouth.forward, null);

        // The animated tongue can rise above the mouth locator. Sample the
        // actual upper surface at the source and at the exit. A small depth
        // of fluid remains on the tongue while the stream clears the tip.
        var up = mouth.TransformVector(Vector3.up);
        var exit = mouth.TransformPoint(new Vector3(0, .01f, .02f));
        var meshes = OralMeshes(person);
        Vector3 AboveTongue(Vector3 at)
        {
            var from = at + up * .12f;
            var to = at - up * .02f;
            float t = 1;
            if (meshes.Tongue != null) VisibleSurface.Sweep(meshes.Tongue, from, to, 0, ref t, out _, out _);
            if (meshes.BodyTongue != null) VisibleSurface.Sweep(meshes.BodyTongue, from, to, 0, ref t, out _, out _);
            return Vector3.Lerp(from, to, t) + up * .02f;
        }
        inside = AboveTongue(inside);
        var axis = (AboveTongue(exit) - inside).normalized;

        // Only a hand raised just below the mouth is a receiving palm.
        // In the two-handed animation the fingers meet between the markers.
        Vector3? palms = null;
        void Include(Transform hand)
        {
            if (hand == null) return;
            var at = hand.position;
            if (at.y >= lip.y || (at - lip).sqrMagnitude > 1.5f * 1.5f) return;
            palms = palms.HasValue ? (palms.Value + at) * .5f : at;
        }
        Include(human.GetRefTransform(Table.RefObjKey.a_n_hand_L));
        Include(human.GetRefTransform(Table.RefObjKey.a_n_hand_R));
        return mouths[person] = (inside, axis, palms);
    }

    // Measure aim against the same posed mesh used for the real impact. This
    // is a read-only query: paint and attachment wait for an actual collision.
    internal static bool Aim(Vector3 from, Vector3 forward, out Vector3 target)
    {
        Collect();
        float distance = 0;
        foreach (var s in surfaces)
        {
            var far = new Vector3(forward.x > 0 ? s.Max.x : s.Min.x, forward.y > 0 ? s.Max.y : s.Min.y,
                forward.z > 0 ? s.Max.z : s.Min.z);
            distance = Math.Max(distance, Vector3.Dot(far - from, forward));
        }
        target = default;
        return distance > 0 && CharacterHit(from, from + forward * distance, 0, null,
            out _, out _, out target, out _) != null;
    }

    private static VisibleSurface CharacterHit(Vector3 from, Vector3 to, float radius, PersonState skip,
        out float fraction, out Surface selected, out Vector3 point, out Vector3 normal, bool allowBody = false,
        bool skipBodyOnly = false)
    {
        fraction = 1f;
        point = normal = default;
        VisibleSurface face = null;
        selected = default;
        var lo = new Vector3(Math.Min(from.x, to.x) - radius, Math.Min(from.y, to.y) - radius, Math.Min(from.z, to.z) - radius);
        var hi = new Vector3(Math.Max(from.x, to.x) + radius, Math.Max(from.y, to.y) + radius, Math.Max(from.z, to.z) + radius);
        foreach (var surface in surfaces)
        {
            // While leaving a skin outlet, only that actor's body is the
            // source. A garment directly over it can catch the first drop.
            if (skip != null && surface.Person == skip &&
                (skipBodyOnly ? surface.Slot.Body : !(allowBody && surface.Slot.Body))) continue;
            if (lo.x > surface.Max.x || hi.x < surface.Min.x || lo.y > surface.Max.y ||
                hi.y < surface.Min.y || lo.z > surface.Max.z || hi.z < surface.Min.z) continue;
            var hit = VisibleSurface.Sweep(surface.Renderer, from, to, radius, ref fraction, out var at, out var n);
            if (hit == null) continue;
            face = hit;
            point = at;
            normal = n;
            selected = surface;
            if (fraction <= 0f) break;
        }
        return face;
    }

    private static VisibleSurface OralHit(PersonState person, Vector3 from, Vector3 to, float radius,
        ref float fraction, out Vector3 point, out Vector3 normal)
    {
        var meshes = OralMeshes(person);
        float best = fraction;
        VisibleSurface result = null;
        Vector3 location = default, direction = default;
        void Test(Renderer mesh)
        {
            if (mesh == null) return;
            var hit = VisibleSurface.Sweep(mesh, from, to, radius, ref best, out var at, out var n);
            if (hit == null) return;
            result = hit;
            location = at;
            direction = n;
        }
        Test(meshes.Face);
        Test(meshes.Teeth);
        Test(meshes.Tongue);
        Test(meshes.BodyTongue);
        fraction = best;
        point = location;
        normal = direction;
        return result;
    }

    internal static bool CrossesMouth(PersonState person, Vector3 from, Vector3 to)
    {
        // A drop resting on a triangle touches it at the end of the edge.
        // Check the open interval, excluding 0.1 mm at either end.
        var d = to - from;
        if (d.sqrMagnitude <= .002f * .002f) return false;
        var trim = d.normalized * .001f;
        float fraction = 1;
        return OralHit(person, from + trim, to - trim, 0, ref fraction, out _, out _) != null;
    }

    internal static VisibleSurface Hit(Vector3 from, Vector3 to, float radius, PersonState emitter,
        bool ignoreEmitter, bool mouth, out PersonState owner, out Vector3 point, out Vector3 normal, out CanvasStore.StrandSlot slot,
        bool paint = true, bool skipBodyOnly = false) =>
        Hit(from, to, radius, emitter, ignoreEmitter, mouth, out owner, out point, out normal, out slot,
            out _, paint, skipBodyOnly);

    internal static VisibleSurface Hit(Vector3 from, Vector3 to, float radius, PersonState emitter,
        bool ignoreEmitter, bool mouth, out PersonState owner, out Vector3 point, out Vector3 normal, out CanvasStore.StrandSlot slot,
        out float fraction, bool paint = true, bool skipBodyOnly = false)
    {
        Collect();
        owner = null;
        slot = default;
        var face = CharacterHit(from, to, radius, ignoreEmitter ? emitter : null,
            out fraction, out var selected, out point, out normal, mouth, skipBodyOnly);
        // During source cooldown the normal contact radius could bridge the
        // open lips. Still stop an actual crossing of the face or oral meshes.
        // Released residue can settle on the tongue at normal contact radius.
        Vector3 oralPoint = default, oralNormal = default;
        var oral = mouth && Available(emitter) ? OralHit(emitter, from, to, ignoreEmitter ? 0 : radius,
            ref fraction, out oralPoint, out oralNormal) : null;
        if (StrandConfig.HitGround.Value && fraction > 0f &&
            World(from, to, radius, ref fraction, out var ground, out var contact, out var direction))
        {
            point = contact;
            normal = direction;
            return VisibleSurface.GroundAt(ground, point);
        }
        if (oral != null)
        {
            // A contact inside the mouth must not paint through the jaw.
            point = oralPoint;
            normal = oralNormal;
            owner = emitter;
            return oral;
        }
        if (face == null) return null;
        owner = selected.Person;
        slot = selected.Slot.Body && face.BodySlot.Body ? face.BodySlot : selected.Slot;
        // Paint just the winning impact. An earlier candidate may be obscured by clothes or scenery.
        // Standalone accessories have no native skin or garment paint channel.
        if (paint && !slot.Accessory && StrandConfig.PaintOnContact.Value)
        {
            try
            {
                if (selected.Hair != null) WearSurfaces.PaintArea(selected.Hair, point, .16f, true);
                else if (selected.Cloth) CanvasStore.WetContact(selected.Renderer, point, point, radius, true, true);
                else CanvasStore.PaintSkin(owner, point, .16f, true);
            }
            catch (Exception ex) { Plugin.Error("Paint strand contact", ex); }
        }
        return face;
    }

    private static bool World(Vector3 from, Vector3 to, float radius, ref float fraction, out Transform ground,
        out Vector3 point, out Vector3 normal)
    {
        ground = null;
        point = normal = default;
        var delta = to - from;
        float distance = delta.magnitude;
        if (distance <= 0f) return false;
        var direction = delta / distance;
        float maxDistance = fraction * distance;
        // Unity default raycast layers exclude Ignore Raycast, including the Obi hair proxies.
        const int layers = ~(1 << 2);
        worldHits ??= new(32);
        int count;
        while (true)
        {
            count = radius > 0
                ? Physics.SphereCastNonAlloc(from, radius, direction, worldHits, maxDistance, layers, QueryTriggerInteraction.Ignore)
                : Physics.RaycastNonAlloc(from, direction, worldHits, maxDistance, layers, QueryTriggerInteraction.Ignore);
            if (count < worldHits.Length) break;
            worldHits = new(worldHits.Length * 2);
        }
        // NonAlloc results need not be ordered. Keep the nearest actual map contact.
        for (int i = 0; i < count; i++)
        {
            var hit = worldHits[i];
            if (hit.distance > maxDistance) continue;
            var collider = hit.collider;
            if (collider == null) continue;
            var transform = collider.transform;
            if (VisibleSurface.BelongsToCharacter(transform) || transform.GetComponentInParent<SkinnedCollisionHelper>() != null) continue;
            maxDistance = hit.distance;
            ground = transform;
            point = hit.point;
            normal = hit.normal;
        }
        if (ground == null) return false;
        fraction = maxDistance / distance;
        return true;
    }
}
