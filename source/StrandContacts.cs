using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static partial class StrandRuntime
{
    private sealed partial class Shot
    {
        // Gravity has almost no tangential component on an underside. Let
        // the mobile layer fall away, retaining its tail bead and the links
        // within the falling liquid. Use the same slope as face runoff.
        private void DrainOverhang(float dt)
        {
            var points = Solver.Points;
            bool released = false, previousReleased = false;
            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                bool drain = false;
                if (p.Pinned && p.Visible && !p.Placing && p.Normal.Y < -.84f &&
                    Solver.Settings.Gravity.Y < 0 && Contacts.TryGetValue(p, out var c) &&
                    c.Person != null && c.Pool == StrandPool.Phase.Flowing)
                {
                    Contacts.Remove(p);
                    p.Position += p.Normal * p.Radius;
                    p.Unpin(Solver.Settings.ReattachDelay);
                    p.Velocity = c.SlideDelta / dt;
                    drain = released = true;
                }
                if (i > 0 && !p.BreakBefore &&
                    ((previousReleased && p.Pinned) ||
                     (drain && points[i - 1].Pinned && !points[i - 1].RootPinned)))
                    Solver.Cut(i);
                previousReleased = drain;
            }
            if (released) Solver.ReleaseUnsupported();
        }

        private void Regrow(float dt)
        {
            var points = Solver.Points;
            float fraction = StrandConfig.SplitFraction.Value;
            float reach = StrandConfig.BridgeDistance.Value;
            float separation = StrandConfig.BridgeSeparation.Value;
            float threshold = StrandConfig.ShedAcceleration.Value;
            int count = points.Count;
            float maxLength = Solver.Settings.MaxStrandLength;
            if (Reposition || dt <= 0 || fraction <= 0 || maxLength <= 0 || (reach <= 0 && threshold <= 0))
            {
                foreach (var binding in Contacts.Values) binding.Touch = null;
                return;
            }
            int space = AvailablePoints;
            for (int i = 0; i < count; i++) if (points[i].Volume > 0) space--;
            for (int i = 0; i < count; i++)
            {
                var p = points[i];
                if (p.Secondary || !Contacts.TryGetValue(p, out var c) || c.Person == null) continue;
                if (p.Rinsed || c.Pool == StrandPool.Phase.Bead || p.Placing || space < 3 ||
                    !StrandRegrowth.CanSplit(p, fraction, Solver.Settings.Density))
                {
                    c.Touch = null;
                    continue;
                }
                bool shed = StrandRegrowth.Shedding(p, threshold, Solver.Settings.Inertia, ref c.Shed);
                // One active branch per donor. When its neck breaks, material
                // remaining at the surface can stretch on the next contact.
                if (c.Branch != null && !c.Branch.BreakBefore &&
                    (!Solver.SurfaceLeak || c.Branch.Supported)) continue;
                bool shared = Solver.SurfaceLeak && c.HasNeighbor && c.LastGroup != 0;
                if (shared && branchedLeaks.Contains(c.LastGroup))
                {
                    c.Touch = null;
                    c.Shed |= shed;
                    continue;
                }
                if (reach <= 0) c.Touch = null;
                if (c.Touch == null && reach > 0)
                {
                    var face = StrandCollision.Near(c.Face, c.Person, Unity(p.Position * UnitsPerMetre),
                        Unity(p.Normal), reach * UnitsPerMetre, out var person, out var at, out _, out var slot);
                    if (face != null)
                    {
                        c.Touch = new Contact { Face = face, Person = person, Slot = slot, Side = 1,
                            FaceAnchor = person != null && face.Renderer != null && face.Renderer == person.Human.Face?.rendFace };
                        c.TouchPosition = Numerics(at) / UnitsPerMetre;
                        c.ClosestGap = N3.Distance(p.Position, c.TouchPosition);
                        continue;
                    }
                }
                N3? other = null;
                N3 normal = default;
                var peer = c.Touch;
                if (peer != null)
                {
                    // Track the same pair of surfaces through the opening motion.
                    if (!StrandCollision.Collectible(peer.Person) || !peer.Face.Read(out var at))
                    {
                        c.Touch = null;
                        continue;
                    }
                    var current = Numerics(at) / UnitsPerMetre;
                    if (StrandMotion.Jumped(current - c.TouchPosition, dt))
                    {
                        c.Touch = null;
                        continue;
                    }
                    c.TouchPosition = current;
                    if (!StrandRegrowth.Opened(ref c.ClosestGap, N3.Distance(c.BeforeSlide, current),
                        N3.Distance(p.Position, current), separation))
                    {
                        // Motion of a drop alone can take it past the sampled face.
                        if (c.ClosestGap > reach) c.Touch = null;
                        continue;
                    }
                    // An opening wider than the whole strand cannot hold a bridge.
                    if (N3.DistanceSquared(p.Position, current) > maxLength * maxLength)
                    {
                        c.Touch = null;
                        continue;
                    }
                    other = current;
                    normal = Numerics(peer.Face.TriangleNormal());
                }
                else if (!shed) continue;
                StrandRegrowth.Split(Solver, p, fraction, StrandConfig.StrandLength.Value, other, normal);
                space -= 3;
                c.Shed = true;
                c.Touch = null;
                c.Branch = points[^2];
                if (shared) branchedLeaks.Add(c.LastGroup);
                Contacts.Add(points[^3], new Contact
                {
                    Face = c.Face.CopyBinding(), Person = c.Person, Start = c.Start, Side = c.Side,
                    Slot = c.Slot, Travel = c.Travel, FaceAnchor = c.FaceAnchor
                });
                if (peer != null)
                {
                    peer.Start = time;
                    Contacts.Add(points[^1], peer);
                }
            }
        }
    }
}
