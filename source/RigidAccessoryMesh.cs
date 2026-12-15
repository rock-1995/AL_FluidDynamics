using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace AL_FluidDynamics;

// Imported rigid ornaments may have discarded the CPU copy. Preserve the
// vertex streams and submesh layout without editing the shared asset.
internal static class RigidAccessoryMesh
{
    internal static Mesh Copy(Mesh source)
    {
        var copy = new Mesh { name = "Fluid accessory surface", hideFlags = HideFlags.HideAndDontSave };
        try
        {
            copy.SetVertexBufferParams(source.vertexCount, source.GetVertexAttributes());
            for (int stream = 0; stream < source.vertexBufferCount; stream++)
            {
                var buffer = source.GetVertexBuffer(stream);
                try
                {
                    var data = Read(buffer, checked(source.vertexCount * source.GetVertexBufferStride(stream)));
                    copy.InternalSetVertexBufferDataFromArray(stream, data.Cast<Il2CppSystem.Array>(), 0, 0, data.Length, 1, MeshUpdateFlags.Default);
                }
                finally { buffer?.Dispose(); }
            }
            var indices = source.GetIndexBuffer();
            try
            {
                int bytes = checked(indices.count * indices.stride);
                var data = Read(indices, bytes);
                copy.SetIndexBufferParams(bytes / (source.indexFormat == IndexFormat.UInt32 ? 4 : 2), source.indexFormat);
                copy.InternalSetIndexBufferDataFromArray(data.Cast<Il2CppSystem.Array>(), 0, 0, data.Length, 1, MeshUpdateFlags.Default);
            }
            finally { indices?.Dispose(); }
            copy.subMeshCount = source.subMeshCount;
            for (int sub = 0; sub < source.subMeshCount; sub++) copy.SetSubMesh(sub, source.GetSubMesh(sub), MeshUpdateFlags.DontRecalculateBounds);
            copy.bounds = source.bounds;
            return copy;
        }
        catch { UnityEngine.Object.Destroy(copy); throw; }
    }
    private static Il2CppStructArray<byte> Read(GraphicsBuffer buffer, int bytes)
    {
        var data = new Il2CppStructArray<byte>(bytes);
        buffer.InternalGetData(data.Cast<Il2CppSystem.Array>(), 0, 0, bytes, 1);
        return data;
    }
}
