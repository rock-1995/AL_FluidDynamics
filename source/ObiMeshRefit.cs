using Obi;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Skinning changes positions, not triangle connectivity. Keep Obi's native
// triangle order/tree and refit its separating planes in place. No global
// mesh-table removal, compaction, triangle sorting or per-update tree allocation.
internal sealed class ObiMeshRefit
{
    private struct Bounds3 { internal N3 Min, Max; }
    private Bounds3[] bounds = Array.Empty<Bounds3>();
    internal unsafe bool Update(ObiColliderWorld world, ObiMeshShapeTracker tracker,
        SkinnedCollisionHelper helper, ref bool reordered)
    {
        var container = world.triangleMeshContainer;
        var mesh = helper._meshCalc;
        var positions = helper._newVert;
        if (mesh == null || positions == null) return false;
        var handle = tracker.handle;
        if (handle != null && handle.isValid && (handle.owner != mesh ||
            container.headers[handle.index].vertexCount != positions.Length))
        {
            reordered = true;
            tracker.UpdateMeshData();
            handle = null;
        }
        if (handle == null || !handle.isValid)
        {
            tracker.UpdateIfNeeded();
            handle = tracker.handle;
        }
        if (handle == null || !handle.isValid) return false;
        // Another mesh owner (for example hair) may have compacted the table
        // before this update. Repair shifted readers even when this pose is equal.
        if (world.colliderShapes[tracker.source.Handle.index].dataIndex != handle.index) reordered = true;
        var header = container.headers[handle.index];
        var current = positions.AsSpan();
        var vertices = new Span<Vector3>((void*)container.vertices.GetIntPtr(), container.vertices.count)
            .Slice(header.firstVertex, header.vertexCount);
        bool changed = false;
        for (int i = 0; i < current.Length; i++)
        {
            var a = current[i]; var b = vertices[i];
            if (a.x != b.x || a.y != b.y || a.z != b.z) { changed = true; break; }
        }
        if (!changed) return false;
        current.CopyTo(vertices);
        if (bounds.Length < header.nodeCount) bounds = new Bounds3[header.nodeCount];
        var nodes = new Span<BIHNode>((void*)container.bihNodes.GetIntPtr(), container.bihNodes.count)
            .Slice(header.firstNode, header.nodeCount);
        var triangles = new Span<Triangle>((void*)container.triangles.GetIntPtr(), container.triangles.count)
            .Slice(header.firstTriangle, header.triangleCount);
        // Native BIH.Build appends both children after their parent. Its node.min
        // is the LEFT subtree maximum; node.max is the RIGHT subtree minimum.
        for (int i = header.nodeCount - 1; i >= 0; i--)
        {
            ref var node = ref nodes[i];
            ref var box = ref bounds[i];
            if (node.firstChild >= 0)
            {
                ref var left = ref bounds[node.firstChild];
                ref var right = ref bounds[node.firstChild + 1];
                node.min = Axis(left.Max, node.axis);
                node.max = Axis(right.Min, node.axis);
                box.Min = N3.Min(left.Min, right.Min);
                box.Max = N3.Max(left.Max, right.Max);
            }
            else
            {
                box.Min = new N3(float.PositiveInfinity);
                box.Max = new N3(float.NegativeInfinity);
                for (int t = node.start, end = t + node.count; t < end; t++)
                {
                    ref var triangle = ref triangles[t];
                    var a = Read(vertices[triangle.i1]);
                    var b = Read(vertices[triangle.i2]);
                    var c = Read(vertices[triangle.i3]);
                    var min = N3.Min(a, N3.Min(b, c));
                    var max = N3.Max(a, N3.Max(b, c));
                    triangle.b.min = new Vector4(min.X, min.Y, min.Z, 0);
                    triangle.b.max = new Vector4(max.X, max.Y, max.Z, 0);
                    box.Min = N3.Min(box.Min, min);
                    box.Max = N3.Max(box.Max, max);
                }
            }
        }
        return true;
    }
    private static N3 Read(Vector3 p) => new(p.x, p.y, p.z);
    private static float Axis(N3 p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;
}
