using Character;
using Obi;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// The collision proxy only identifies the object that was hit. A binding keeps
// the vertices and barycentric coordinates of the actual drawn triangle.
internal sealed partial class VisibleSurface
{
    private static readonly Dictionary<IntPtr, SurfaceMesh> meshes = new();
    private readonly record struct Candidate(Renderer Renderer, Bounds Bounds);
    private static readonly Dictionary<IntPtr, List<Candidate>> ownerRenderers = new();
    private static readonly Dictionary<IntPtr, List<Candidate>> personRenderers = new();
    private static readonly List<(Renderer renderer, float bound)> candidates = new();
    private static readonly Queue<Renderer> preparation = new();
    private static readonly HashSet<IntPtr> queued = new();
    private static readonly List<IntPtr> invalid = new();
    private readonly SurfaceMesh surface;
    private readonly int i, j, k, index;
    private Vector3 bary;
    internal Vector3 Weights => bary;
    private readonly GroundPose ground;
    private readonly Vector3 groundLocal;
    private static readonly Dictionary<IntPtr, GroundPose> groundPoses = new();
    private sealed class GroundPose
    {
        internal readonly Transform Transform;
        internal Matrix4x4 Matrix;
        internal bool Exists;
        private int sampled = -1;
        internal GroundPose(Transform transform) => Transform = transform;
        internal void Sample()
        {
            if (sampled == Revision) return;
            sampled = Revision;
            Exists = Transform != null;
            if (Exists) Matrix = Transform.localToWorldMatrix;
        }
    }
    internal Renderer Renderer => surface?.Renderer;
    internal bool OnCharacter => surface?.OnCharacter == true;
    internal static bool BelongsTo(Transform root, VisibleSurface face, ObiColliderBase owner)
    {
        var renderer = face?.Renderer;
        return (renderer != null && renderer.transform.IsChildOf(root)) ||
            (owner != null && owner.transform.IsChildOf(root));
    }
    internal static bool BelongsToCharacter(Transform transform)
    {
        var people = Human._list;
        for (int n = 0; people != null && n < people.Count; n++)
        {
            var human = people[n];
            if (Runtime.Alive(human) && transform.IsChildOf(human.Transform)) return true;
        }
        return false;
    }
    internal bool SameMesh(VisibleSurface other) => surface != null && ReferenceEquals(surface, other?.surface);
    internal object MeshIdentity => (object)surface?.Body ?? surface;
    // Slide mutates the barycentric weights. Two drops at the same spot
    // must not subsequently move one another by sharing a binding.
    internal VisibleSurface CopyBinding() => new(surface, index, bary);
    internal VisibleSurface Touching(Vector3 point, float radius, bool stationary)
    {
        if (surface == null || !Drawn(surface.Renderer)) return null;
        float squared = radius * radius;
        if (stationary && Read(out var previous) && (previous - point).sqrMagnitude <= squared) return this;
        return Closest(surface.Renderer, point, ref squared);
    }
    internal bool Exists => surface != null ? surface.Exists : ground.Exists;
    internal static bool Finite(Vector3 point) => float.IsFinite(point.x) && float.IsFinite(point.y) && float.IsFinite(point.z);
    internal static int Revision { get; private set; }
    internal static void NextPose()
    {
        Revision++;
        ownerRenderers.Clear();
        personRenderers.Clear();
    }

    internal static void Prepare(Human human)
    {
        var hit = human.Body?.GetChaHitCtrl();
        foreach (var renderer in human.GameObject.GetComponentsInChildren<Renderer>(false))
        {
            if (!Drawn(renderer) || (hit != null && renderer.transform.IsChildOf(hit.transform)) ||
                WearSurfaces.IsFilmRenderer(renderer)) continue;
            if (meshes.TryGetValue(renderer.Pointer, out var existing) && existing.Matches()) continue;
            if (queued.Add(renderer.Pointer)) preparation.Enqueue(renderer);
        }
    }

    internal static void PrepareNext()
    {
        // Spread the reusable surface/index setup over character-ready frames.
        // Actual contacts still rebake the current pose and use exact triangles.
        if (preparation.Count == 0) return;
        var renderer = preparation.Dequeue();
        queued.Remove(renderer.Pointer);
        if (!Drawn(renderer)) return;
        var posed = GetMesh(renderer);
        if (posed.Update()) posed.Lookup();
    }

    internal static void ReleaseInvalid()
    {
        invalid.Clear();
        foreach (var pair in meshes) if (!pair.Value.Matches()) invalid.Add(pair.Key);
        foreach (var key in invalid) { meshes[key].Dispose(); meshes.Remove(key); }
    }

    private VisibleSurface(SurfaceMesh surface, int index, Vector3 bary)
    {
        this.surface = surface;
        surface.RememberLayout();
        this.index = index;
        var t = surface.Triangles;
        i = t[index]; j = t[index + 1]; k = t[index + 2];
        this.bary = bary;
    }

    private VisibleSurface(GroundPose pose, Vector3 point)
    {
        ground = pose;
        groundLocal = pose.Transform.InverseTransformPoint(point);
    }

    // Settling only changes who owns this resting drop. Reuse its native floor
    // footprint, including on the invisible H floor shared by distant scenery.
    internal static VisibleSurface Ground(ObiColliderBase owner, Vector3 point)
        => GroundAt(owner.transform, point);

    internal static VisibleSurface GroundAt(Transform tr, Vector3 point)
    {
        if (!groundPoses.TryGetValue(tr.Pointer, out var pose) || pose.Transform == null)
            groundPoses[tr.Pointer] = pose = new GroundPose(tr);
        return new VisibleSurface(pose, point);
    }

    internal static VisibleSurface Sweep(Renderer renderer, Vector3 from, Vector3 to, float radius,
        ref float fraction, out Vector3 point, out Vector3 normal)
    {
        point = normal = default;
        var mesh = GetMesh(renderer);
        if (!mesh.Update()) return null;
        var delta = to - from;
        float reach = radius + .5f * fraction * delta.magnitude;
        if (mesh.Bounds.SqrDistance(from + delta * (.5f * fraction)) > reach * reach) return null;
        int face = mesh.Lookup().Sweep(new(from.x, from.y, from.z), new(delta.x, delta.y, delta.z),
            radius, ref fraction, out var w);
        if (face < 0) return null;
        VisibleSurface result = null;
        // An overlapping droplet can start within reach of both sides of
        // a seam. Resolve simultaneous hits on the unified skin by distance.
        if (fraction == 0 && mesh.Body?.Topology is { } skin)
        {
            float best = radius * radius;
            int hit = skin.Find(skin.First(mesh.Part) + face / 3, new(from.x, from.y, from.z), ref best, out var weights);
            if (hit >= 0) result = mesh.Body.Binding(hit, weights);
        }
        result ??= new VisibleSurface(mesh, face, new(w.X, w.Y, w.Z));
        result.Read(out point);
        normal = result.TriangleNormal();
        var side = from + fraction * delta - point;
        if (Vector3.Dot(normal, side.sqrMagnitude > 1e-12f ? side : -delta) < 0) normal = -normal;
        return result;
    }

    // Only read after Read() has sampled this pose.
    internal Vector3 TriangleNormal() => surface == null ? default : surface.Normal(i, j, k);

    // The strand owns this binding. Advance in the posed triangle, and only
    // visit its mesh index when crossing an edge. A curved jaw or lip cannot
    // be followed with a free world-space tangent offset.
    internal VisibleSurface Slide(Vector3 current, Vector3 shift, ref CanvasStore.StrandSlot slot, bool faceDrop = false)
    {
        var target = current + shift;
        if (surface.Interior(i, j, k, target, out var weights, out int exit))
        {
            bary = weights;
            return this;
        }
        if (faceDrop && surface.FaceSkin)
        {
            var weights3 = new N3(bary.x, bary.y, bary.z);
            int next = index;
            surface.WalkFace(ref next, ref weights3, new N3(shift.x, shift.y, shift.z));
            var w = new Vector3(weights3.X, weights3.Y, weights3.Z);
            if (next != index) return new VisibleSurface(surface, next, w);
            bary = w;
            return this;
        }
        float squared = shift.sqrMagnitude;
        if (slot.Body && surface.Body?.Get() is { } skin)
        {
            int face = SkinFace;
            int next = skin.Find(face, new(target.x, target.y, target.z), ref squared, out var w, exit);
            if (next < 0) return this;
            if (next == face)
            {
                bary = new Vector3(w.X, w.Y, w.Z);
                return this;
            }
            var binding = surface.Body.Binding(next, w);
            slot = binding.BodySlot;
            return binding;
        }
        return Closest(surface.Renderer, target, ref squared) ?? this;
    }

    internal VisibleSurface Rebind(Renderer replacement)
    {
        if (surface == null || replacement == null || !Drawn(replacement)) return null;
        var next = GetMesh(replacement);
        if (surface.Rejected(next)) return null;
        if (!next.Update()) return null;
        if (next == surface) return this;
        if (!surface.Compatible(next)) return null;
        if (surface.FaceSkin) next.FaceSkin = true;
        return new VisibleSurface(next, index, bary);
    }

    // A replacement may carry hundreds of contacts. Resolve and check it
    // once per old renderer per pose, including when it is still missing.
    internal VisibleSurface RebindSlot(CanvasStore.StrandSlot slot)
    {
        if (surface == null) return null;
        if (surface.RemapRevision != Revision)
        {
            surface.RemapRevision = Revision;
            surface.Remap = Rebind(slot.Resolve())?.surface;
        }
        var next = surface.Remap;
        return next == null ? null : new VisibleSurface(next, index, bary);
    }

    internal bool Read(out Vector3 center)
    {
        center = default;
        if (surface == null)
        {
            ground.Sample();
            if (!ground.Exists) return false;
            ref var m = ref ground.Matrix;
            var v = groundLocal;
            center = new Vector3(
                m.m00*v.x + m.m01*v.y + m.m02*v.z + m.m03,
                m.m10*v.x + m.m11*v.y + m.m12*v.z + m.m13,
                m.m20*v.x + m.m21*v.y + m.m22*v.z + m.m23);
            return Finite(center);
        }
        if (!surface.Update()) return false;
        center = surface.Point(i,j,k,bary);
        return Finite(center);
    }

    private static bool Drawn(Renderer r)
    {
        if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy ||
            r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return false;
        return r.TryCast<SkinnedMeshRenderer>() != null || r.TryCast<MeshRenderer>() != null;
    }

    internal static VisibleSurface Bind(ObiColliderBase owner, Vector3 point, float reach)
    {
        float best = reach * reach;
        var hair = WearSurfaces.VisibleRenderer(owner);
        if (hair != null && Drawn(hair)) return Closest(hair, point, ref best);
        if (!ownerRenderers.TryGetValue(owner.Pointer, out var renderers))
            ownerRenderers[owner.Pointer] = renderers = RenderersFor(owner);
        return Search(renderers, point, ref best);
    }

    private static VisibleSurface Search(List<Candidate> renderers, Vector3 point, ref float best)
    {
        candidates.Clear();
        foreach (var item in renderers)
        {
            float distance = item.Bounds.SqrDistance(point);
            if (distance <= best) candidates.Add((item.Renderer, distance));
        }
        candidates.Sort(static (a,b) => a.bound.CompareTo(b.bound));
        VisibleSurface result = null;
        foreach (var (r, bound) in candidates)
        {
            if (bound > best) break;
            var selected = Closest(r, point, ref best);
            if (selected != null) result = selected;
        }
        return result;
    }

    private static List<Candidate> RenderersFor(ObiColliderBase owner)
    {
        var result = new List<Candidate>();
        var tr = owner.transform;
        var people = Human._list;
        for (int i = 0; people != null && i < people.Count; i++)
        {
            var human = people[i];
            if (!Runtime.Alive(human) || !tr.IsChildOf(human.Transform)) continue;
            if (personRenderers.TryGetValue(human.Pointer, out var existing)) return existing;
            var hit = human.Body?.GetChaHitCtrl();
            foreach (var r in human.GameObject.GetComponentsInChildren<Renderer>(false))
            {
                if (!Drawn(r) || (hit != null && r.transform.IsChildOf(hit.transform)) || WearSurfaces.IsFilmRenderer(r)) continue;
                result.Add(new(r, r.bounds));
            }
            personRenderers[human.Pointer] = result;
            return result;
        }

        for (var branch = tr; branch != null && result.Count == 0; branch = branch.parent)
        {
            if (branch.GetComponent<AL.H.HScene>() != null) break;
            foreach (var r in branch.GetComponentsInChildren<Renderer>(false))
                if (Drawn(r)) result.Add(new(r, r.bounds));
        }
        if (result.Count == 0)
        {
            foreach (var r in Object.FindObjectsOfType<Renderer>())
                if (Drawn(r) && !WearSurfaces.IsFilmRenderer(r) && r.GetComponentInParent<SkinnedCollisionHelper>() == null)
                    result.Add(new(r, r.bounds));
        }
        return result;
    }

    internal static VisibleSurface Closest(Renderer renderer, Vector3 point, ref float best)
    {
        var posed = GetMesh(renderer);
        if (!posed.Update()) return null;
        // Renderer bounds often cover the character's entire animation range.
        // A baked pose is much tighter: avoid building an index for every
        // distant garment just because their renderer bounds overlap the hit.
        if (posed.Bounds.SqrDistance(point) > best) return null;
        int face = posed.Lookup().Find(new N3(point.x, point.y, point.z), ref best, out var bary);
        return face < 0 ? null : new VisibleSurface(posed, face,
            new Vector3(bary.X, bary.Y, bary.Z));
    }

    private static SurfaceMesh GetMesh(Renderer renderer)
    {
        if (!meshes.TryGetValue(renderer.Pointer, out var posed) || !posed.Exists)
        {
            posed?.Dispose();
            meshes[renderer.Pointer] = posed = new SurfaceMesh(renderer);
        }
        return posed;
    }

    private sealed partial class SurfaceMesh
    {
        internal readonly Renderer Renderer;
        internal int RemapRevision = -1;
        internal SurfaceMesh Remap;
        internal readonly bool OnCharacter;
        private readonly SkinnedMeshRenderer skin;
        private readonly MeshFilter filter;
        private Mesh original;
        private MeshLayout layout;
        private WeakReference<SurfaceMesh> rejected;
        private Mesh baked;
        private readonly Il2CppSystem.Collections.Generic.List<Vector3> vertices = new();
        private IntPtr localData;
        private int vertexCount;
        private Matrix4x4 matrix;
        private N3[] world;
        private TriangleLookup lookup;
        private Matrix4x4 indexedMatrix;
        private int revision = -1, worldRevision = -1;
        private int presenceRevision = -1;
        private bool exists;
        private bool disposed;
        private bool unreadable;
        private Bounds localBounds;
        internal Bounds Bounds;
        internal int[] Triangles;
        internal bool FaceSkin;
        private SkinTopology faceTopology;
        private Func<int, N3> faceVertex;

        internal void WalkFace(ref int offset, ref N3 weights, N3 step)
        {
            if (faceTopology == null)
            {
                var vertices = ReferenceVertices(!original.isReadable, out _);
                faceTopology = new SkinTopology(new[] { vertices }, new[] { Triangles }, null);
                faceVertex = Vertex;
            }
            faceTopology.WalkFace(Triangles, faceVertex, ref offset, ref weights, step);
        }
        internal SurfaceMesh(Renderer renderer)
        {
            Renderer = renderer;
            OnCharacter = BelongsToCharacter(renderer.transform);
            skin = renderer.TryCast<SkinnedMeshRenderer>();
            filter = skin == null ? renderer.GetComponent<MeshFilter>() : null;
            original = skin != null ? skin.sharedMesh : filter?.sharedMesh;
        }
        internal bool Matches()
        {
            if (disposed || Renderer == null) return false;
            var current = skin != null ? skin.sharedMesh : filter?.sharedMesh;
            if (current == null) return false;
            if (current == original) return !FaceSkin || current.vertexCount == vertexCount;
            // Pregnancy releases/recreates its mesh lease at native character
            // boundaries. The same renderer and vertex layout still describe
            // the same attachment, even when the previous clone was destroyed.
            if (skin == null || layout == null) return false;
            var readable = current;
            if (!readable.isReadable) readable = Bake();
            if (!layout.Matches(readable)) return false;
            original = current;
            localData = IntPtr.Zero;
            revision = worldRevision = presenceRevision = -1;
            return true;
        }
        // Lifetime and visibility are separate: temporary character hiding
        // retains the same mesh and attachment, but contributes no draw points.
        internal bool Exists
        {
            get
            {
                if (presenceRevision != Revision)
                {
                    presenceRevision = Revision;
                    exists = Matches();
                }
                return exists;
            }
        }
        private Mesh Bake()
        {
            // Scene unload can destroy the native bake target independently
            // of the wrapper. A new layout may also be checked before posing.
            if (baked == null) baked = new Mesh { name = "Fluid attachment surface", hideFlags = HideFlags.DontUnloadUnusedAsset };
            // Compensate for renderer scale here. ToWorld applies it once
            // through the full matrix, as on the painted surface.
            skin.BakeMesh(baked, true);
            return baked;
        }
        internal bool Update()
        {
            if (revision == Revision) return localData != IntPtr.Zero;
            if (unreadable || !Exists || !Drawn(Renderer)) { revision = Revision; localData = IntPtr.Zero; return false; }
            revision = Revision;
            matrix = Renderer.localToWorldMatrix;
            if (skin == null && localData != IntPtr.Zero) { UpdateBounds(); return true; }
            var readable = original;
            if (skin != null)
            {
                readable = Bake();
            }
            else if (!readable.isReadable)
            {
                // Rigid ornaments with no bone data can bake to an empty mesh.
                // Read their geometry once, then update only the transform.
                if ((baked == null || baked.vertexCount == 0) && StrandCollision.IsAccessory(Renderer))
                {
                    // A queued bake may have run before the accessory was equipped.
                    if (baked != null) Object.Destroy(baked);
                    try { baked = RigidAccessoryMesh.Copy(original); }
                    catch (Exception ex)
                    {
                        unreadable = true;
                        Plugin.Error("Read accessory mesh " + original.name, ex);
                        return false;
                    }
                }
                else if (baked == null)
                {
                    var temp = new GameObject("Fluid rigid mesh reader");
                    try
                    {
                        var reader = temp.AddComponent<SkinnedMeshRenderer>();
                        reader.enabled = false; reader.sharedMesh = original;
                        baked = new Mesh { hideFlags = HideFlags.DontUnloadUnusedAsset }; reader.BakeMesh(baked);
                    }
                    finally { Object.Destroy(temp); }
                }
                readable = baked;
            }
            localBounds = readable.bounds;
            UpdateBounds();
            readable.GetVertices(vertices);
            vertexCount = vertices.Count;
            localData = vertexCount == 0 || (Body?.Topology is { } topology && !SameVertexCount(topology))
                ? IntPtr.Zero : vertices._items.Pointer + 4 * IntPtr.Size;
            return localData != IntPtr.Zero;
        }
        private void UpdateBounds()
        {
            var e = localBounds.extents;
            Bounds = new Bounds(matrix.MultiplyPoint3x4(localBounds.center), new Vector3(
                MathF.Abs(matrix.m00)*e.x + MathF.Abs(matrix.m01)*e.y + MathF.Abs(matrix.m02)*e.z,
                MathF.Abs(matrix.m10)*e.x + MathF.Abs(matrix.m11)*e.y + MathF.Abs(matrix.m12)*e.z,
                MathF.Abs(matrix.m20)*e.x + MathF.Abs(matrix.m21)*e.y + MathF.Abs(matrix.m22)*e.z) * 2);
        }
        private N3 ToWorld(N3 v) => new(
            matrix.m00*v.X + matrix.m01*v.Y + matrix.m02*v.Z + matrix.m03,
            matrix.m10*v.X + matrix.m11*v.Y + matrix.m12*v.Z + matrix.m13,
            matrix.m20*v.X + matrix.m21*v.Y + matrix.m22*v.Z + matrix.m23);

        internal unsafe Vector3 Point(int i, int j, int k, Vector3 bary)
        {
            var v = (N3*)localData;
            var p = Body?.Topology == null ? ToWorld(v[i]*bary.x + v[j]*bary.y + v[k]*bary.z)
                : Vertex(i)*bary.x + Vertex(j)*bary.y + Vertex(k)*bary.z;
            return new Vector3(p.X, p.Y, p.Z);
        }

        internal Vector3 Normal(int i, int j, int k)
        {
            var a = Vertex(i);
            var n = N3.Cross(Vertex(j) - a, Vertex(k) - a);
            float length = n.Length();
            return length > 0 ? new Vector3(n.X / length, n.Y / length, n.Z / length) : default;
        }

        // A rigid accessory may use its readable asset directly, without
        // ever owning a baked copy. Only save its layout on a real binding.
        internal void RememberLayout()
        {
            if (layout != null && Triangles != null) return;
            var readable = baked != null ? baked : original;
            layout ??= new MeshLayout(readable);
            EnsureTriangles(readable);
        }

        // GetMesh replaces a SurfaceMesh when its vertex layout changes.
        // Skip baking and comparing an already rejected candidate until then.
        internal bool Rejected(SurfaceMesh next) =>
            rejected != null && rejected.TryGetTarget(out var previous) && previous == next;

        internal bool Compatible(SurfaceMesh next)
        {
            if (layout == null) return false;
            if (next.layout == layout) return true;
            if (!layout.Matches(next.baked != null ? next.baked : next.original))
            {
                rejected = new WeakReference<SurfaceMesh>(next);
                return false;
            }
            next.layout = layout;
            return true;
        }

        internal bool Interior(int i, int j, int k, Vector3 target, out Vector3 weights, out int exit)
        {
            var a = Vertex(i);
            var u = Vertex(j) - a;
            var w = Vertex(k) - a;
            var q = new N3(target.x, target.y, target.z) - a;
            var normal = N3.Cross(u, w);
            float determinant = normal.LengthSquared();
            weights = default;
            exit = -1;
            if (determinant <= 0) return false;
            float y = N3.Dot(normal, N3.Cross(q, w)) / determinant;
            float z = N3.Dot(normal, N3.Cross(u, q)) / determinant;
            float x = 1 - y - z;
            if (!(x >= 0 && y >= 0 && z >= 0))
            {
                exit = x <= y && x <= z ? 0 : y <= z ? 1 : 2;
                return false;
            }
            weights = new Vector3(x, y, z);
            return true;
        }

        private void EnsureTriangles(Mesh readable)
        {
            if (Triangles == null)
            {
                if (skin != null) layout ??= new MeshLayout(readable);
                var indices = new List<int>();
                for (int sub = 0; sub < readable.subMeshCount; sub++)
                    if (readable.GetTopology(sub) == MeshTopology.Triangles) indices.AddRange(readable.GetTriangles(sub).ToArray());
                Triangles = indices.ToArray();
            }
        }

        internal unsafe TriangleLookup Lookup()
        {
            if (Body?.Get() is { } topology && Body.Pose(Part)) return topology.Lookup(Part);
            if (worldRevision == revision || (lookup != null && skin == null && indexedMatrix.Equals(matrix))) return lookup;
            EnsureTriangles(baked != null ? baked : original);
            if (world == null || world.Length != vertices.Count)
            {
                world = new N3[vertices.Count];
                lookup = new TriangleLookup(Triangles, world);
            }
            var local = (N3*)localData;
            for (int n = 0; n < world.Length; n++) world[n] = ToWorld(local[n]);
            lookup.Refit();
            worldRevision = revision;
            indexedMatrix = matrix;
            return lookup;
        }
        internal void Dispose()
        {
            Body?.Clear();
            disposed = true;
            exists = false;
            localData = IntPtr.Zero;
            if (baked != null) Object.Destroy(baked);
        }
    }

    // Capture once with the first binding, while the old mesh is alive. Compare
    // only on replacement, never per frame. Indices and UVs identify the vertex
    // correspondence; vertex positions may change with the pregnancy shape.
    private sealed class MeshLayout
    {
        private readonly int vertices;
        internal readonly Vector2[] uv;
        private readonly (MeshTopology topology, int[] indices)[] submeshes;
        internal MeshLayout(Mesh mesh)
        {
            vertices = mesh.vertexCount;
            uv = mesh.uv.ToArray();
            submeshes = new (MeshTopology, int[])[mesh.subMeshCount];
            for (int i = 0; i < submeshes.Length; i++)
                submeshes[i] = (mesh.GetTopology(i), mesh.GetIndices(i).ToArray());
        }
        internal bool Matches(Mesh mesh)
        {
            if (mesh.vertexCount != vertices || mesh.subMeshCount != submeshes.Length) return false;
            for (int i = 0; i < submeshes.Length; i++)
            {
                var previous = submeshes[i];
                if (mesh.GetTopology(i) != previous.topology || mesh.GetIndexCount(i) != previous.indices.Length ||
                    !mesh.GetIndices(i).ToArray().AsSpan().SequenceEqual(previous.indices)) return false;
            }
            return mesh.uv.ToArray().AsSpan().SequenceEqual(uv);
        }
    }

    internal static void Clear()
    {
        foreach (var mesh in meshes.Values) mesh.Dispose();
        meshes.Clear();
        preparation.Clear();
        queued.Clear();
        invalid.Clear();
        groundPoses.Clear();
        ownerRenderers.Clear();
        personRenderers.Clear();
        candidates.Clear();
    }
}
