using AL.H;
using Obi;
using UnityEngine;

namespace AL_FluidDynamics;

internal static class NativeBodyContact
{
    internal static ObiColliderHandle Find(PersonState person, Vector3 worldPoint)
    {
        if (!Runtime.Alive(person?.Human)) return null;
        var collider = StrandCollision.NearestPart(person, worldPoint)?.obiCollider;
        // Handle's getter creates a missing proxy. Only use an existing entry
        // and confirm that the world has not recycled its index.
        var handle = collider?.shapeHandle;
        if (handle == null || !handle.isValid) return null;
        var handles = ObiColliderWorld.instance?.colliderHandles;
        if (handles == null || (uint)handle.index >= handles.Count) return null;
        var current = handles[handle.index];
        return current?.owner?.Pointer == collider.Pointer ? current : null;
    }
}

internal static class NativeShotContact
{
    internal static bool Dispatch(PersonState person, Vector3 worldPoint)
    {
        try
        {
            if (!StrandRuntime.Enabled || !Plugin.IncludeGameFlows.Value || StaticStains.Hidden ||
                Runtime.Transitioning || Runtime.Ending || !Runtime.Alive(person?.Human)) return false;
            var scene = HScene.Instance;
            if (scene == null || scene.IsEnded || scene.IsDisposed || SceneActors.Find(scene, person.Human) == null)
                return false;
            var paste = scene._siruPasteCtrl;
            if (paste == null || !paste._isInit || paste._solver == null) return false;
            var handle = NativeBodyContact.Find(person, worldPoint);
            if (handle == null) return false;

            // Proc only reads distance and bodyB. AL decides eligibility,
            // affected regions, stage and duplicate suppression for this action.
            var batch = new ObiNativeContactList(1, 16);
            try
            {
                batch.Add(new Oni.Contact { bodyB = handle.index, distance = 0 });
                paste.Proc(paste._solver, batch);
                return true;
            }
            finally { batch.Dispose(); }
        }
        catch (Exception ex)
        {
            Plugin.Error("Native shot contact", ex);
            return false;
        }
    }
}
