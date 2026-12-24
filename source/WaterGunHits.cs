using Obi;
using UnityEngine;

namespace AL_FluidDynamics;

internal static class WaterGunHits
{
    internal static void Dispatch(WaterGunObiCollision receiver, PersonState person,
        List<(Vector3 point, Vector3 normal)> hits)
    {
        if (hits.Count == 0 || receiver == null || !Runtime.Alive(person?.Human) ||
            receiver._human?.Pointer != person.Human.Pointer) return;
        var solver = receiver._solver;
        if (solver == null) return;

        var space = solver.transform;
        var saved = solver.m_Simplices;
        bool pool = receiver._isFFPool;
        var batch = new ObiNativeContactList(hits.Count, 16);
        ObiNativeIntList temporary = null;
        try
        {
            foreach (var (point, normal) in hits)
            {
                var handle = NativeBodyContact.Find(person, point);
                if (handle == null || ObiUtils.GetCategoryFromFilter(handle.owner.Filter) != 2) continue;
                // AL projects from point + 0.1 * normal along -normal.
                batch.Add(new Oni.Contact
                {
                    bodyA = 0, bodyB = handle.index, distance = 0,
                    pointB = space.InverseTransformPoint(point),
                    normal = space.InverseTransformDirection(normal.normalized)
                });
            }
            if (batch.count == 0) return;

            // AL reads simplices[bodyA] even when the pool branch skips particle disposal.
            if (saved == null || saved.count == 0)
            {
                temporary = new ObiNativeIntList(1, 16);
                temporary.Add(0);
                solver.m_Simplices = temporary;
            }
            receiver._isFFPool = true;
            receiver.Solver_OnCollision(solver, batch);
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
}
