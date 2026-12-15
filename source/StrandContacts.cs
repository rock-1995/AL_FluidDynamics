using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static partial class StrandRuntime
{
    private sealed partial class Shot
    {
        private void Regrow(float dt)
        {
            var points = Solver.Points;
            float fraction = StrandConfig.SplitFraction.Value;
            float reach = StrandConfig.BridgeDistance.Value;
            float separation = StrandConfig.BridgeSeparation.Value;
            float threshold = StrandConfig.ShedAcceleration.Value;
            int count = points.Count;
            if (Reposition || dt <= 0 || fraction <= 0 || (reach <= 0 && threshold <= 0))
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
                if (c.Pool == StrandPool.Phase.Bead || p.Placing || space < 3 ||
                    !StrandRegrowth.CanSplit(p, fraction, Solver.Settings.Density))
                {
                    c.Touch = null;
                    continue;
                }
                bool shed = StrandRegrowth.Shedding(p, threshold, Solver.Settings.Inertia, ref c.Shed);
                // One active branch per donor. When its neck breaks, material
                // remaining at the surface can stretch on the next contact.
                if (c.Branch != null && !c.Branch.BreakBefore) continue;
                if (reach <= 0) c.Touch = null;
                if (c.Touch == null && reach > 0)
                {
                    var face = StrandCollision.Near(c.Face, c.Person, Unity(p.Position * UnitsPerMetre),
                        Unity(p.Normal), reach * UnitsPerMetre, out var person, out var at, out _, out var slot);
                    if (face != null)
                    {
                        c.Touch = new Contact { Face = face, Person = person, Slot = slot, Side = 1 };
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
                    if (!StrandCollision.Available(peer.Person) || !peer.Face.Read(out var at))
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
                    other = current;
                    normal = Numerics(peer.Face.TriangleNormal());
                }
                else if (!shed) continue;
                StrandRegrowth.Split(Solver, p, fraction, StrandConfig.StrandLength.Value, other, normal);
                space -= 3;
                c.Shed = true;
                c.Touch = null;
                c.Branch = points[^2];
                Contacts.Add(points[^3], new Contact
                {
                    Face = c.Face.CopyBinding(), Person = c.Person, Start = c.Start, Side = c.Side,
                    Slot = c.Slot, Travel = c.Travel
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
