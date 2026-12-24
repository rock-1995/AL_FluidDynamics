using Character;
using System.Runtime.CompilerServices;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static partial class StrandCollision
{
    // Read the already skinned Obi proxies. Never call UpdateCollisionMesh,
    // upload geometry or run the native solver to answer a proximity query.
    private sealed class Part
    {
        internal CmpHit.HitComponents Native;
        private Mesh mesh;
        private N3[] world;
        private N3 min, max;
        private TriangleLookup lookup;
        private bool indexed;

        internal bool Sample(CmpHit.HitComponents item)
        {
            var skin = item?.skinnedCollisionHelper;
            if (skin == null || !skin._isInit || item.obiCollider == null ||
                !item.obiCollider.isActiveAndEnabled) return false;
            var current = skin._meshCalc;
            var vertices = skin._newVert;
            if (current == null || vertices == null || vertices.Length == 0) return false;
            var local = vertices.AsSpan();
            if (mesh != current || world == null || world.Length != local.Length)
            {
                world = new N3[local.Length];
                mesh = current;
                lookup = null;
            }
            Native = item;
            var m = item.obiCollider.transform.localToWorldMatrix;
            min = new N3(float.PositiveInfinity);
            max = new N3(float.NegativeInfinity);
            for (int i = 0; i < local.Length; i++)
            {
                var v = local[i];
                var p = new N3(m.m00*v.x + m.m01*v.y + m.m02*v.z + m.m03,
                               m.m10*v.x + m.m11*v.y + m.m12*v.z + m.m13,
                               m.m20*v.x + m.m21*v.y + m.m22*v.z + m.m23);
                world[i] = p;
                min = N3.Min(min, p);
                max = N3.Max(max, p);
            }
            indexed = false;
            return true;
        }

        internal float DistanceSquared(N3 point) => N3.DistanceSquared(point, N3.Clamp(point, min, max));
        internal TriangleLookup Lookup()
        {
            lookup ??= new TriangleLookup(mesh.triangles.ToArray(), world);
            if (!indexed) { lookup.Refit(); indexed = true; }
            return lookup;
        }
    }

    private sealed class Body
    {
        internal readonly PersonState Person;
        internal readonly List<Surface> Targets = new();
        internal readonly List<Surface> Accessories = new();
        internal readonly List<Part> Parts = new();
        internal int Count;
        private int revision = -1;
        internal Body(PersonState person) => Person = person;

        internal void Sample()
        {
            if (revision == VisibleSurface.Revision) return;
            revision = VisibleSurface.Revision;
            Count = 0;
            var hit = Person.Human.Body?.GetChaHitCtrl();
            if (hit?.objList == null) return;
            foreach (var item in hit.objList)
            {
                if (Count == Parts.Count) Parts.Add(new Part());
                if (Parts[Count].Sample(item)) Count++;
            }
        }

        internal bool Nearby(N3 point, N3 normal, float reach, bool samePerson)
        {
            // Some models and scenes don't own any active body proxies.
            if (Count == 0) return true;
            // The collision hull may sit inside clothing or trail the final
            // rendered pose. Only the exact surface sees the configured reach.
            float pad = reach + .03f * StrandRuntime.UnitsPerMetre;
            float limit = pad * pad;
            Part first = null;
            for (int i = 0; i < Count; i++)
            {
                var part = Parts[i];
                if (part.DistanceSquared(point) > limit) continue;
                if (!samePerson || first != null) return true;
                first = part;
            }
            // One region of the body normally overlaps its own wet mark.
            // A folded region can also contain a second, opposing sheet.
            return first != null && first.Lookup().Opposite(point, normal, -1, -1, -1, ref limit, out _) >= 0;
        }
    }

    private static readonly ConditionalWeakTable<PersonState, Body> bodyCache = new();
    private static readonly List<Body> nearBodies = new();
    private static Body For(PersonState person)
    {
        if (!bodyCache.TryGetValue(person, out var body)) bodyCache.Add(person, body = new Body(person));
        return body;
    }

    // Native reactions identify the hit by its body collider, even though
    // the renderer receiving the droplet can cover many different parts.
    internal static CmpHit.HitComponents NearestPart(PersonState person, Vector3 position)
    {
        var body = For(person);
        body.Sample();
        var p = new N3(position.x, position.y, position.z);
        float best = float.PositiveInfinity;
        CmpHit.HitComponents hit = null;
        for (int i = 0; i < body.Count; i++)
        {
            var part = body.Parts[i];
            if (part.DistanceSquared(p) > best) continue;
            if (part.Lookup().Find(p, ref best, out _) >= 0) hit = part.Native;
        }
        return hit;
    }

    // Input/output positions and reach are in AL world units, just like Hit.
    // This probe does not paint or fire a second native hit event.
    internal static VisibleSurface Near(VisibleSurface source, PersonState from, Vector3 position,
        Vector3 normal, float reach, out PersonState owner, out Vector3 point,
        out Vector3 direction, out CanvasStore.StrandSlot slot)
    {
        owner = null;
        point = direction = default;
        slot = default;
        Collect();
        if (nearBodies.Count == 0)
            foreach (var s in surfaces)
            {
                var body = For(s.Person);
                if (!nearBodies.Contains(body))
                {
                    nearBodies.Add(body);
                    body.Targets.Clear();
                    body.Accessories.Clear();
                    body.Sample();
                }
                body.Targets.Add(s);
                if (s.Slot.Accessory) body.Accessories.Add(s);
            }

        var p = new N3(position.x, position.y, position.z);
        var n = new N3(normal.x, normal.y, normal.z);
        float best = reach * reach;
        VisibleSurface result = null;
        bool onAccessory = IsAccessory(source.Renderer);
        foreach (var body in nearBodies)
        {
            // An ornament can extend beyond every body proxy. Check its
            // own bounds even when the body cannot supply a second surface.
            var targets = onAccessory || body.Nearby(p, n, reach, body.Person == from)
                ? body.Targets : body.Accessories;
            foreach (var s in targets)
            {
                if (position.x < s.Min.x - reach || position.x > s.Max.x + reach ||
                    position.y < s.Min.y - reach || position.y > s.Max.y + reach ||
                    position.z < s.Min.z - reach || position.z > s.Max.z + reach) continue;
                var face = source.Opposite(s.Renderer, p, n, ref best);
                if (face == null) continue;
                result = face;
                owner = s.Person;
                slot = s.Slot;
            }
        }
        if (result == null || !result.Read(out point)) return null;
        direction = result.TriangleNormal();
        return result;
    }
}

internal sealed partial class VisibleSurface
{
    internal VisibleSurface Opposite(Renderer renderer, N3 position, N3 normal, ref float best)
    {
        if (!meshes.TryGetValue(renderer.Pointer, out var other) || !other.Exists)
            other = GetMesh(renderer);
        if (!other.Update() || other.Bounds.SqrDistance(new Vector3(position.X, position.Y, position.Z)) > best)
            return null;
        var lookup = other.Lookup();
        int x = -1, y = -1, z = -1;
        if (other.Body?.Topology is { } skin && skin == surface?.Body?.Topology)
        {
            var map = skin.Nodes[surface.Part];
            x = map[i]; y = map[j]; z = map[k];
        }
        else if (other == surface) { x = i; y = j; z = k; }
        int hit = lookup.Opposite(position, normal, x, y, z, ref best, out var w);
        if (hit < 0) return null;
        return new VisibleSurface(other, hit, new Vector3(w.X, w.Y, w.Z));
    }
}
