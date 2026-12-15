using AL.H;
using Obi;
using UnityEngine;
using CameraCollision = AL.H.Flow.ObiCollision;

namespace AL_FluidDynamics;

// Route a real strand hit through AL's camera-pour contact handler. Body
// part selection, reactions and gameplay effects belong to that handler.
internal static class NativePourContact
{
    internal static bool Dispatch(FluidFlowManager manager, PersonState person, Vector3 worldPoint)
    {
        try
        {
            var scene = HScene.Instance;
            if (manager == null || scene == null || manager._hScene != scene || scene._siruPasteCtrl == null)
                return false;
            var solver = manager._emitter?.GetComponentInParent<ObiSolver>(true);
            var receiver = solver?.GetComponent<CameraCollision>();
            if (receiver == null || receiver._solver != solver) return false;

            var handle = NativeBodyContact.Find(person, worldPoint);
            if (handle == null || ObiUtils.GetCategoryFromFilter(handle.owner.Filter) != 2 ||
                handle.owner.Target?.Pointer != person.Human.Pointer) return false;

            // OnCollision reads simplices[bodyA] even on the FF-pool path.
            // An empty solver needs one readable index, but no real particle.
            // Do not resize or overwrite a list owned by the physics backend.
            var saved = solver.m_Simplices;
            bool pool = receiver._isFFPool;
            var batch = new ObiNativeContactList(1, 16);
            ObiNativeIntList temporary = null;
            try
            {
                batch.Add(new Oni.Contact
                {
                    bodyA = 0, bodyB = handle.index, distance = 0,
                    pointB = solver.transform.InverseTransformPoint(worldPoint),
                    // A zero projection direction skips only FFDecalProc.
                    // StrandCollision has already painted the selected surface.
                    normal = Vector4.zero
                });
                if (saved == null || saved.count == 0)
                {
                    temporary = new ObiNativeIntList(1, 16);
                    temporary.Add(0);
                    solver.m_Simplices = temporary;
                }
                // Skip AL's non-pool kill/teleport path. Only the strand
                // solver owns the impacting point.
                receiver._isFFPool = true;
                receiver.OnCollision(solver, batch);
                return true;
            }
            finally
            {
                receiver._isFFPool = pool;
                if (temporary != null)
                {
                    solver.m_Simplices = saved;
                    temporary.Dispose();
                }
                batch.Dispose();
            }
        }
        catch (Exception ex)
        {
            Plugin.Error("Native camera contact", ex);
            return false;
        }
    }
}
