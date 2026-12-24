using Character;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

// Optional managed API. Expressions owns trigger timing and the eyelid/lip
// samples. Only a skin-space address crosses the frame boundary.
public static class FaceFluidBridge
{
    public static bool IsActive(Human human) =>
        Plugin.Enabled?.Value == true && StrandConfig.UseStrands?.Value == true && !Runtime.Clearing &&
        Runtime.Shown(human) && (WaterGunStream.Owns(human) || (StrandRuntime.Enabled && !Runtime.Transitioning &&
            (!Runtime.People.TryGetValue(human.Pointer, out var person) || !person.InWater)));

    public static bool TryEmit(Human human, bool tear, int triangleOffset, Vector3 barycentric,
        float radiusWorld, float volumeScale, float viscosity, float slideSpeed, float lifetime, int track)
    {
        if (!IsActive(human)) return false;
        var skin = human.Face?.rendFace?.TryCast<SkinnedMeshRenderer>();
        var mesh = skin?.sharedMesh;
        if (mesh == null || !VisibleSurface.CanBindFace(skin)) return false;
        // A zero-size emission is consumed so the fallback cannot duplicate it.
        if (radiusWorld <= 0 || volumeScale <= 0) return true;
        // The caller's track identifies an outlet. Do not join consecutive
        // emissions by track alone, since a gap may open as the pose changes.
        StrandRuntime.EnqueueFace(new(human, skin, mesh, triangleOffset, barycentric, radiusWorld,
            volumeScale, new(human.Pointer, tear, viscosity, slideSpeed, lifetime)));
        return true;
    }

    public static void Clear(Human human, bool tears, bool saliva)
    {
        if (human is not null && (tears || saliva)) StrandRuntime.ClearFace(human.Pointer, tears, saliva);
    }

    public static Human CurrentHuman(Human human)
    {
        if (human is null) return null;
        if (Runtime.People.TryGetValue(human.Pointer, out var owner)) human = owner.Human;
        return Runtime.Alive(human) ? human : null;
    }

    public static bool HasDrops(Human human) => human is not null && StrandRuntime.HasFaceDrops(human.Pointer);
}

internal sealed partial class VisibleSurface
{
    internal static bool CanBindFace(SkinnedMeshRenderer skin) => Drawn(skin);

    internal static VisibleSurface BindFace(SkinnedMeshRenderer renderer, int offset, Vector3 weights)
    {
        var mesh = GetMesh(renderer);
        if (!mesh.Update()) return null;
        mesh.RememberLayout();
        // SkinPoint.Index is the offset of the first vertex index, not a face number.
        if (offset < 0 || offset > mesh.Triangles.Length - 3) return null;
        mesh.FaceSkin = true;
        return new VisibleSurface(mesh, offset, weights);
    }
}

internal static partial class StrandRuntime
{
    // Match the existing per-character Expressions pool. These drops do not
    // displace shots from any gameplay outlet or count as gameplay hits.
    private const int FaceCapacity = 512;
    internal sealed class FaceFlow
    {
        internal readonly IntPtr Actor;
        internal readonly bool Tear;
        internal readonly float Viscosity, Speed, Lifetime;
        internal FaceFlow(IntPtr actor, bool tear, float viscosity, float speed, float lifetime)
        {
            Actor = actor; Tear = tear;
            Viscosity = viscosity; Speed = speed; Lifetime = lifetime;
        }
    }
    internal readonly record struct FaceSeed(Human Human, SkinnedMeshRenderer Renderer, Mesh Mesh,
        int Offset, Vector3 Weights, float Radius, float VolumeScale, FaceFlow Flow);
    private static readonly List<FaceSeed> pendingFaces = new();

    internal static void EnqueueFace(FaceSeed seed) => pendingFaces.Add(seed);

    private static PersonState gunTarget;
    internal static void SetGunTarget(PersonState person)
    {
        ClearWash();
        gunTarget = person;
        foreach (var s in shots)
        {
            bool selected = false;
            if (person != null)
            {
                selected = s.Face != null && s.Owner == person;
                if (!selected)
                    foreach (var c in s.Contacts.Values)
                        if (c.Person == person) { selected = true; break; }
            }
            s.InGun = selected;
        }
    }

    internal static bool HasFaceDrops(IntPtr actor)
    {
        Runtime.People.TryGetValue(actor, out var owner);
        foreach (var s in shots)
            if (s.Face != null && (s.Face.Actor == actor || s.Owner == owner || s.Owner.Human.Pointer == actor))
                return true;
        foreach (var seed in pendingFaces) if (seed.Flow.Actor == actor) return true;
        return false;
    }

    internal static void ClearFace(IntPtr actor, bool tears, bool saliva)
    {
        Runtime.People.TryGetValue(actor, out var owner);
        bool Match(FaceFlow f, PersonState person) => f != null && (f.Actor == actor ||
            (person != null && (owner == person || person.Human.Pointer == actor))) && (f.Tear ? tears : saliva);
        pendingFaces.RemoveAll(seed => Match(seed.Flow, null));
        if (shots.RemoveAll(s => Match(s.Face, s.Owner)) != 0 && shots.Count == 0 && !WaterGunStream.Active)
            StrandRenderer.Hide();
    }

    internal static bool HasGunDeposits => StrandConfig.UseStrands.Value &&
        (pendingFaces.Count != 0 || shots.Exists(static s => s.InGun));

    private static void BindFaces(double now, PersonState waterTarget)
    {
        if (pendingFaces.Count == 0) return;
        int kept = 0;
        for (int i = 0; i < pendingFaces.Count; i++)
        {
            var seed = pendingFaces[i];
            if (waterTarget != null && seed.Flow.Actor != waterTarget.Human.Pointer)
            {
                pendingFaces[kept++] = seed;
                continue;
            }
            // TryEmit already accepted this sample. A change of input mode
            // before rendering does not invalidate its mesh address.
            if (!Runtime.Shown(seed.Human) ||
                seed.Renderer == null || seed.Human.Face?.rendFace != seed.Renderer ||
                seed.Renderer.sharedMesh != seed.Mesh) continue;
            var person = waterTarget ?? Runtime.Register(seed.Human);
            if (person.InWater) continue;
            var face = VisibleSurface.BindFace(seed.Renderer, seed.Offset, seed.Weights);
            if (face == null || !face.Read(out var position)) continue;
            shots.Add(new Shot(person, seed, face, Numerics(position) / UnitsPerMetre, now) { InGun = waterTarget != null });
        }
        pendingFaces.RemoveRange(kept, pendingFaces.Count - kept);
    }

    internal static void DrawWithWater(WaterJet jet, PersonState target)
    {
        if (!HasGunDeposits)
        {
            if (jet != null) MeasurePools(jet);
            return;
        }
        double now = Time.timeAsDouble;
        AdvanceShots(now, jet);
    }

    private sealed partial class Shot
    {
        internal readonly FaceFlow Face;

        internal Shot(PersonState person, FaceSeed seed, VisibleSurface binding, N3 position, double now)
        {
            Face = seed.Flow;
            Owner = Sender = person;
            Flow = true;
            Route = -3;
            var settings = StrandConfig.Create(0, leak: true);
            settings.MaxPoints = 1;
            settings.EmissionDuration = 0;
            settings.Viscosity = Face.Viscosity;
            Solver = new(settings, position, default);
            collide = Collide;
            var p = Solver.Points[0];
            float r = seed.Radius / UnitsPerMetre;
            p.Volume = 4f / 3 * MathF.PI * r * r * r * 1e6f * seed.VolumeScale;
            p.Radius = MathF.Min(settings.MaxRadius, r * MathF.Cbrt(seed.VolumeScale));
            p.RootPinned = false;
            p.Pin(position, Numerics(binding.TriangleNormal()));
            p.Supported = true;
            Contacts[p] = new Contact { Face = binding, Person = person, Side = 1, Start = now, FaceAnchor = true };
        }

        // Preserve the expression solver's damping and release at an actual
        // overhang. A stale position or an unrelated strand of hair is never
        // used as the starting point of a tear.
        private bool FollowFace(StrandPoint p, Contact c, N3 normal, float dt, ref N3 velocity)
        {
            if ((Face.Speed <= 0 && c.Pool != StrandPool.Phase.Flowing) || p.Age == 0) { velocity = default; return true; }
            velocity = c.FaceVelocity = N3.Lerp(velocity, c.FaceVelocity,
                1 - MathF.Exp(-Face.Viscosity * dt));
            if (normal.Y >= -.84f || p.Age <= .04f + .007f * Face.Viscosity) return true;
            Contacts.Remove(p);
            p.Position = c.BeforeSlide + p.Radius * normal;
            p.Unpin(Solver.Settings.ReattachDelay);
            p.Velocity = velocity;
            p.LeaveFrame();
            return false;
        }
    }
}
