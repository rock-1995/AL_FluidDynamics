using FluidFlow;
using UnityEngine;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal sealed partial class VisibleSurface
{
    // Only the active pieces of one character's body canvas participate.
    // The canvas also contains every hidden clothing-dependent body variant.
    internal sealed class BodySkin
    {
        private readonly List<SurfaceMesh> parts = new(), active = new();
        private int[] written;
        private int failed = -1;
        internal SkinTopology Topology { get; private set; }

        internal void Observe(FFCanvas canvas, string key)
        {
            active.Clear();
            var surfaces = canvas.Surfaces;
            for (int i = 0; surfaces != null && i < surfaces.Count; i++)
            {
                var renderer = surfaces[i].Renderer;
                if (!Drawn(renderer)) continue;
                var mesh = GetMesh(renderer);
                if (!mesh.HasGeometry || active.Contains(mesh)) continue;
                mesh.BodySlot = new CanvasStore.StrandSlot(key, i, true);
                active.Add(mesh);
            }
            bool changed = active.Count != parts.Count;
            for (int i = 0; !changed && i < parts.Count; i++)
                changed = parts[i] != active[i] || parts[i].Body != this;
            if (!changed) return;
            Clear();
            foreach (var mesh in active)
            {
                mesh.Body = this;
                mesh.SkinRevision = -1;
                mesh.Part = parts.Count;
                parts.Add(mesh);
            }
        }

        internal void Clear()
        {
            foreach (var part in parts)
            {
                if (part.Body != this) continue;
                part.Body = null;
                part.SkinRevision = -1;
            }
            parts.Clear();
            Topology = null;
            written = null;
            failed = -1;
        }

        // Lazily build once for the selected layout. A pose is needed only
        // if an imported mesh has no readable bind vertices.
        internal SkinTopology Get()
        {
            if (Topology != null || failed == Revision) return Topology;
            failed = Revision;
            int n = parts.Count;
            var vertices = new N3[n][];
            var indices = new int[n][];
            var uv = new N2[n][];
            bool posed = false;
            foreach (var part in parts)
            {
                if (!part.Exists) return null;
                if (!part.Readable) posed = true;
            }
            for (int i = 0; i < n; i++)
            {
                var source = parts[i];
                if (posed && !source.Update()) return null;
                vertices[i] = source.ReferenceVertices(posed, out uv[i]);
                indices[i] = source.Triangles;
            }
            Topology = new SkinTopology(vertices, indices, uv, posed) { Sample = Pose };
            written = new int[Topology.Positions.Length];
            Array.Fill(written, -1);
            return Topology;
        }

        // Transforms are evaluated only for pieces touched in this pose.
        // Either side may be sampled first. Both read one welded edge.
        internal bool Pose(int index)
        {
            var part = parts[index];
            if (part.SkinRevision == Revision) return true;
            if (!part.Update() || !part.SameVertexCount(Topology)) return false;
            part.WriteSkin(Topology, written);
            return true;
        }

        internal VisibleSurface Binding(int face, N3 weights)
        {
            int p = Topology.Part(face);
            int local = (face - Topology.First(p)) * 3;
            return new VisibleSurface(parts[p], local, new Vector3(weights.X, weights.Y, weights.Z));
        }

        internal int[] Written => written;
    }

    private sealed partial class SurfaceMesh
    {
        internal BodySkin Body;
        internal CanvasStore.StrandSlot BodySlot;
        internal int Part;
        internal int SkinRevision = -1;
        internal bool Readable => original.isReadable;
        internal bool HasGeometry => original != null && original.vertexCount > 0 && original.subMeshCount > 0;
        internal bool SameVertexCount(SkinTopology topology) => topology.Nodes[Part].Length == vertexCount;

        // A pinned drop may be read before any collision query. Publish just
        // its vertices, so a later lookup and both sides of the seam use the
        // exact same pose without requiring a full refit for resting drops.
        private unsafe N3 Vertex(int i)
        {
            var local = (N3*)localData;
            if (Body?.Topology is not { } topology) return ToWorld(local[i]);
            int id = topology.Nodes[Part][i];
            if (Body.Written[id] != Revision)
            {
                topology.Positions[id] = ToWorld(local[i]);
                Body.Written[id] = Revision;
            }
            return topology.Positions[id];
        }

        internal unsafe N3[] ReferenceVertices(bool posed, out N2[] uv)
        {
            Mesh mesh = posed && skin != null ? baked : original;
            EnsureTriangles(mesh);
            uv = null;
            if (!posed)
            {
                var input = mesh.vertices;
                var bind = new N3[input.Length];
                System.Runtime.InteropServices.MemoryMarshal.Cast<Vector3, N3>(input.AsSpan()).CopyTo(bind);
                return bind;
            }
            var tex = mesh.uv;
            uv = new N2[tex.Length];
            System.Runtime.InteropServices.MemoryMarshal.Cast<Vector2, N2>(tex.AsSpan()).CopyTo(uv);
            var positions = new N3[vertexCount];
            var local = (N3*)localData;
            for (int i = 0; i < positions.Length; i++) positions[i] = ToWorld(local[i]);
            return positions;
        }

        internal unsafe void WriteSkin(SkinTopology topology, int[] written)
        {
            int[] map = topology.Nodes[Part];
            var local = (N3*)localData;
            for (int i = 0; i < map.Length; i++)
            {
                int id = map[i];
                if (written[id] == Revision) continue;
                topology.Positions[id] = ToWorld(local[i]);
                written[id] = Revision;
            }
            SkinRevision = Revision;
            topology.Refit(Part);
        }
    }

    internal CanvasStore.StrandSlot BodySlot => surface?.BodySlot ?? default;
    internal int SkinFace => surface?.Body?.Topology is { } skin ? skin.First(surface.Part) + index / 3 : -1;
    internal bool SharesSkinVertex(VisibleSurface other)
    {
        var skin = surface?.Body?.Topology;
        if (skin == null || other.surface?.Body?.Topology != skin) return false;
        int[] a = skin.Indices[surface.Part], b = skin.Indices[other.surface.Part];
        for (int s = index; s < index + 3; s++)
        for (int t = other.index; t < other.index + 3; t++)
            if (a[s] == b[t]) return true;
        return false;
    }
}
