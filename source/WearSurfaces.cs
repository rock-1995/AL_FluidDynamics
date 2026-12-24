using AL.H;
using Character;
using FluidFlow;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Obi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

internal static class WearSurfaces
{
    // Total collision budget for one character, shared by every native hair slot.
    internal const int HairFaceBudget = 1024;
    private sealed class Item
    {
        internal GameObject Root;
        internal PersonState Person;
        internal string Id;
        internal readonly List<Target> Targets = new();
        internal int Seen, ProvidedCount;

        internal bool Matches(PersonState person, string id, Il2CppReferenceArray<Renderer> provided)
        {
            if (Person != person || Id != id || Root == null || Targets.Count == 0 ||
                ProvidedCount != (provided?.Length ?? -1)) return false;
            foreach (var target in Targets)
                if (target.Source == null || (provided != null &&
                    provided[target.SourceIndex]?.Pointer != target.Source.Pointer)) return false;
            return true;
        }
    }
    internal sealed class Target : IDisposable
    {
        internal Renderer Source;
        internal int SourceIndex;
        internal PersonState Person;
        internal string Key;
        internal int FaceBudget, OriginalFaces;
        internal int SourceQueue, DepthQueue = 3001, ColorQueue = 3002;
        internal SurfaceGeometry Geometry;
        internal SurfaceCanvas Layer;
        internal GameObject ContactObject;
        internal ObiCollider Collider;
        internal MeshCollider Shape;
        internal bool Failed;
        private float nextShape;
        internal bool Visible => Source != null && Source.enabled && !Source.forceRenderingOff &&
            Source.gameObject.activeInHierarchy && Person.Human.VisibleAll && Plugin.HairFlow.Value;

        internal void Prepare()
        {
            PrepareGeometry();
            ContactObject = new GameObject("FluidDynamics low-poly contact");
            ContactObject.SetActive(false);
            ContactObject.layer = 2; // Ignore Raycast in Unity. Obi has its own filter.
            ContactObject.transform.SetParent(Source.transform, false);
            Shape = ContactObject.AddComponent<MeshCollider>();
            Shape.excludeLayers = ~0;
            Shape.sharedMesh = Geometry.Collision;
            Collider = ContactObject.AddComponent<ObiCollider>();
            Collider.sourceCollider = Shape;
            Collider.Filter = ObiUtils.MakeFilter(ObiUtils.CollideWithEverything, 2);
            ByCollider[Collider.Pointer] = this;
            ContactObject.SetActive(true);
        }
        internal void PrepareGeometry() => Geometry ??= new SurfaceGeometry(Source, FaceBudget);
        internal void Update(bool needCollision)
        {
            needCollision &= FaceBudget > 0;
            bool visible = Visible;
            if (ContactObject != null && ContactObject.activeSelf != (visible && needCollision))
                ContactObject.SetActive(visible && needCollision);
            if (!visible || Failed) { Layer?.Show(false); return; }
            if (ContactObject == null && needCollision) Prepare();
            if (Layer == null && Saved.ContainsKey(Key)) EnsureLayer();
            if (Geometry == null) return;
            if (Layer != null)
            {
                Layer.Show(true);
                Geometry.Bake();
                Layer.Refresh();
            }
            if (needCollision && Time.time >= nextShape)
            {
                nextShape = Time.time + .12f;
                if (Geometry.UpdateCollision())
                {
                    Shape.sharedMesh = Geometry.Collision;
                    Collider.Tracker?.TryCast<ObiMeshShapeTracker>()?.UpdateMeshData();
                }
            }
        }
        private bool EnsureLayer()
        {
            if (Layer != null) return true;
            var body = Person.Human?.FluidFlow?.List?.Get(HumanFluidFlow.GroupList.Group.Body);
            if (body == null) return false;
            Geometry ??= new SurfaceGeometry(Source, FaceBudget);
            Layer = SurfaceCanvas.FromBody(Geometry, body);
            if (Layer == null) return false;
            Layer.SetQueues(DepthQueue, ColorQueue);
            ByCanvas[Layer.Canvas.Pointer] = this;
            if (!ExitLayers.Contains(Key)) RestoreSaved();
            return true;
        }
        internal void RestoreSaved()
        {
            if (!Saved.TryGetValue(Key, out var saved) || Layer == null || !Layer.BindLiveTexture()) return;
            TextureCopy.Copy(saved, Layer.Texture);
            Layer.Canvas.OnTextureChannelUpdated.Invoke(Layer.Effect.targetTextureChannel ?? (TextureChannel)Layer.Effect.TextureChannelReference);
            Saved.Remove(Key);
            ExitLayers.Remove(Key);
            Discard(saved);
        }
        internal void RestoreHExit()
        {
            if (ExitLayers.Contains(Key) && Visible && !Person.Human.IsReloading && EnsureLayer()) RestoreSaved();
        }
        internal void Land(Vector3 point, float radius, float film)
        {
            if (radius <= 0 || Failed || !Visible || Source.bounds.SqrDistance(point) > radius * radius || !EnsureLayer()) return;
            PaintStroke(point, point, radius, Color.white, film + CanvasStore.RetainedVolume(Layer.Simulator));
        }
        internal void PaintStroke(Vector3 from, Vector3 point, float radius, Color color, float amount)
        {
            if (radius <= 0 || Failed || !Visible || amount <= 0 || Source.bounds.SqrDistance(point) > radius * radius) return;
            if (!EnsureLayer()) return;
            Geometry.Bake();
            var channel = Layer.Effect.targetTextureChannel ?? (TextureChannel)Layer.Effect.TextureChannelReference;
            var brush = FFBrush.Fluid(color, amount, 1);
            if ((point - from).sqrMagnitude <= 1e-10f)
                BrushExtension.DrawSphere(Layer.Canvas, channel, brush, point, radius, ComponentMask.All);
            else
                BrushExtension.DrawCapsule(Layer.Canvas, channel, brush, from, point, radius, ComponentMask.All);
            Layer.Effect.ResetTimeout();
            Layer.Simulator.ResetTimeout();
        }
        internal void Snapshot()
        {
            if (ExitLayers.Contains(Key) || Layer?.Texture == null || !Layer.Texture.IsCreated() || !Plugin.Keep ||
                !Plugin.HairFlow.Value) return;
            if (!Saved.TryGetValue(Key, out var saved))
            {
                saved = new RenderTexture(Layer.Texture.descriptor) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (!saved.Create()) { Object.Destroy(saved); return; }
                Saved.Add(Key, saved);
            }
            TextureCopy.Copy(Layer.Texture, saved);
        }
        internal void ClearLayer()
        {
            if (Layer?.Canvas is not null) ByCanvas.Remove(Layer.Canvas.Pointer);
            Layer?.Dispose(); Layer = null;
        }
        public void Dispose()
        {
            if (Collider is not null) ByCollider.Remove(Collider.Pointer);
            if (ContactObject != null) { ContactObject.SetActive(false); Object.Destroy(ContactObject); }
            ClearLayer();
            Geometry?.Dispose(); Geometry = null;
        }
    }

    private static readonly Dictionary<IntPtr,Item> Items = new();
    // The water scene suspends ordinary canvases and may use a different model.
    // Keep only renderer metadata here, never a paint layer or an Obi collider.
    private static readonly Dictionary<IntPtr,Item> WaterHair = new();
    internal static void ClearWaterHair() => WaterHair.Clear();
    private static readonly Dictionary<string, Renderer> StrandRenderers = new();
    private static readonly Dictionary<IntPtr,Target> ByCollider = new(), ByCanvas = new();
    internal static bool OwnsHairCollider(ObiColliderBase collider) => collider != null && ByCollider.ContainsKey(collider.Pointer);
    internal static Renderer VisibleRenderer(ObiColliderBase collider) =>
        ByCollider.TryGetValue(collider.Pointer, out var target) ? target.Source : null;
    internal static Renderer ResolveStrandRenderer(string key) => StrandRenderers.GetValueOrDefault(key);
    internal static void CollectStrandSurfaces()
    {
        foreach (var item in Items.Values)
            if (StrandCollision.Collectible(item.Person)) CollectHair(item);
    }

    private static void CollectHair(Item item)
    {
        foreach (var target in item.Targets)
            StrandCollision.Add(target.Source, item.Person, false, target, CanvasStore.StrandSlot.ForHair(target.Key));
    }

    internal static void WetAdhesion(ObiSolver solver, ObiColliderBase owner, Vector3 point, bool nativeContact, bool landed)
    {
        if (!ByCollider.TryGetValue(owner.Pointer, out var target)) return;
        // A registered solver already feeds native hair contacts into QueueStrokes.
        bool queued = nativeContact && Solvers.ContainsKey(solver.Pointer);
        if (!queued || landed) PaintArea(target, point, queued ? 0 : .16f, landed);
    }
    internal static void PaintArea(Target hit, Vector3 point, float film, bool landed)
    {
        float radius = Plugin.HairPaintRadius.Value;
        if (radius <= 0) return;
        // The collider determines the material family and character. A nearby
        // skin canvas never participates in a hair contact, even inside the sphere.
        foreach (var item in Items.Values)
        {
            if (item.Person != hit.Person) continue;
            foreach (var target in item.Targets)
                if (landed) target.Land(point, radius, film);
                else target.PaintStroke(point, point, radius, Color.white, film);
        }
    }
    internal static bool IsFilmRenderer(Renderer renderer) => renderer.name == "FluidDynamics hair film";
    private static readonly Dictionary<string,RenderTexture> Saved = new();
    private static readonly HashSet<string> ExitLayers = new();
    internal static void CaptureHExit(PersonState person, Human human)
    {
        foreach (var item in Items.Values)
        {
            if (item.Person != person || item.Root == null || !item.Root.transform.IsChildOf(human.Transform)) continue;
            foreach (var target in item.Targets)
            {
                target.Snapshot();
                if (Saved.ContainsKey(target.Key)) ExitLayers.Add(target.Key);
            }
        }
    }
    private sealed class ContactHistory
    {
        internal ObiSolver Solver;
        internal Dictionary<(Target target, int particle), (Vector3 local, float life)> Previous = new(), Current = new();
        internal readonly Dictionary<(Target target, Vector3Int cell), ContactCell> Cells = new();
    }
    private struct ContactCell
    {
        internal Vector3 Fresh;
        internal int NewCount;
    }
    private readonly record struct Stroke(Target Target, Vector3 To, float Amount);
    private static readonly Dictionary<IntPtr,ContactHistory> Solvers = new();
    private static readonly List<Stroke> Hits = new();
    private static readonly List<IntPtr> deadSolvers = new();
    private static readonly List<Bounds> liveBounds = new();
    private static readonly HashSet<IntPtr> participants = new();
    private static readonly ObiSolver.CollisionCallback Handler = (Action<ObiSolver,ObiNativeContactList>)Contacts;
    private static int generation;

    internal static void Watch(ObiEmitterCtrl ctrl)
    {
        if (!Plugin.HairFlow.Value) return;
        var infos = ctrl._emitterInfos;
        if (infos != null) foreach (var info in infos)
            if (info?.Emitter != null) Watch(info.Emitter.solver ?? info.Emitter.GetComponentInParent<ObiSolver>(true));
    }
    internal static void Watch(ObiSolver solver)
    {
        if (!Plugin.HairFlow.Value || MassageScope.Active || !NativeSlime.Contains(solver) || Solvers.ContainsKey(solver.Pointer)) return;
        solver.add_OnCollision(Handler);
        Solvers.Add(solver.Pointer,new() { Solver = solver });
    }
    internal static void BeginDiscovery() => generation++;
    internal static bool PrepareNext()
    {
        if (!Plugin.ParticlesActive || !Plugin.HairFlow.Value) return false;
        foreach (var item in Items.Values)
            foreach (var target in item.Targets)
            {
                if (!target.Visible || target.Failed || target.FaceBudget <= 0) continue;
                try
                {
                    if (target.Geometry == null) { target.PrepareGeometry(); return true; }
                    if (target.ContactObject == null)
                    {
                        target.Prepare(); target.ContactObject.SetActive(false); return true;
                    }
                }
                catch (Exception ex) { target.Failed = true; target.Dispose(); Plugin.Error("Prepare hair surface", ex); return true; }
            }
        return false;
    }
    internal static void Discover(PersonState person, bool water = false)
    {
        var human = person.Human;
        if (!Plugin.HairFlow.Value || human.IsReloading || !human.Component.gameObject.activeInHierarchy) return;
        var hairs = human.Hair?.Hairs;
        if (hairs == null) return;
        for (int i = 0; i < hairs.Length; i++)
        {
            var hair = hairs[i];
            if (hair?.Obj == null) continue;
            var item = Add(water ? WaterHair : Items, person, hair.Obj, "hair/" + i + "/" + hair.Info?.Id,
                hair.Cmp?.rendHair ?? hair.Renderers, HairFaceBudget / hairs.Length);
            if (water) CollectHair(item);
        }
    }
    private static Item Add(Dictionary<IntPtr,Item> cache, PersonState person, GameObject root, string id,
        Il2CppReferenceArray<Renderer> provided, int budget)
    {
        if (cache.TryGetValue(root.Pointer, out var known))
        {
            if (known.Matches(person, id, provided)) { known.Seen = generation; return known; }
            // A character reload can replace the renderers under the same root.
            foreach (var target in known.Targets) { target.Snapshot(); target.Dispose(); }
            cache.Remove(root.Pointer);
        }
        var item = new Item { Root = root, Person = person, Id = id, Seen = generation,
            ProvidedCount = provided?.Length ?? -1 };
        var canvases = root.GetComponentsInChildren<FFCanvas>(true);
        var mapped = new HashSet<IntPtr>();
        foreach (var canvas in canvases)
        {
            bool handlesFluid = false;
            foreach (var channel in canvas.TextureChannelDescriptors)
                if (((TextureChannel)channel.TextureChannelReference)?.name == "Fluid") { handlesFluid = true; break; }
            if (!handlesFluid) continue;
            foreach (var surface in canvas.SurfaceDescriptors)
                if (surface.Renderer != null) mapped.Add(surface.Renderer.Pointer);
        }
        var renderers = provided ?? root.GetComponentsInChildren<Renderer>(true);
        var seen = new HashSet<IntPtr>();
        for (int index = 0; index < renderers.Length; index++)
        {
            var r = renderers[index];
            if (r == null || mapped.Contains(r.Pointer) || !seen.Add(r.Pointer)) continue;
            if (provided == null && IsFilmRenderer(r)) continue;
            var mesh = r.TryCast<SkinnedMeshRenderer>()?.sharedMesh ?? r.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || r.sharedMaterials.Length == 0) continue;
            string path = r.name;
            for (var parent = r.transform; parent != null && parent.Pointer != root.transform.Pointer; parent = parent.parent)
                path = parent.GetSiblingIndex() + "/" + path;
            int faces = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetTopology(i) == MeshTopology.Triangles) faces += (int)mesh.GetIndexCount(i) / 3;
            if (faces == 0) continue;
            int queue = r.sharedMaterials.Where(m => m != null).Select(m => m.renderQueue).DefaultIfEmpty(0).Max();
            item.Targets.Add(new() { Source = r, SourceIndex = index, Person = person, OriginalFaces = faces, SourceQueue = queue,
                Key = person.Key + "/" + id + "/" + path + "/" + mesh.name });
        }
        int total = item.Targets.Sum(t => t.OriginalFaces);
        int minimum = item.Targets.Count <= budget ? 1 : 0;
        int weighted = budget - minimum * item.Targets.Count;
        int assigned = 0;
        long cumulative = 0;
        foreach (var t in item.Targets)
        {
            cumulative += t.OriginalFaces;
            int share = (int)(weighted * cumulative / total);
            t.FaceBudget = minimum + share - assigned;
            assigned = share;
        }
        return cache[root.Pointer] = item;
    }
    internal static void EndDiscovery()
    {
        foreach (var pair in Items.ToArray())
            if (pair.Value.Seen != generation || pair.Value.Root == null)
            {
                foreach (var target in pair.Value.Targets)
                { target.Snapshot(); target.Dispose(); }
                Items.Remove(pair.Key);
            }
        // Prime every wet part before any part can blend. For exactly
        // coincident surfaces, choose a stable hair slot independently of the
        // camera's transparent-object distance sort.
        var ordered = new List<Target>();
        StrandRenderers.Clear();
        int depth = 3001;
        foreach (var item in Items.Values)
            foreach (var t in item.Targets)
            {
                ordered.Add(t);
                StrandRenderers[t.Key] = t.Source;
                depth = Math.Max(depth, t.SourceQueue + 1);
            }
        ordered.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        for (int i = 0; i < ordered.Count; i++)
        {
            var t = ordered[i];
            if (ExitLayers.Count != 0 && Plugin.Keep && !Runtime.Transitioning) t.RestoreHExit();
            int color = depth + 1 + i;
            if (t.DepthQueue == depth && t.ColorQueue == color) continue;
            t.DepthQueue = depth;
            t.ColorQueue = color;
            t.Layer?.SetQueues(depth, color);
        }
    }
    private static void Contacts(ObiSolver solver, ObiNativeContactList contacts)
    {
        try
        {
            if (!Plugin.ParticlesActive || Runtime.Transitioning || ByCollider.Count == 0 || !Solvers.TryGetValue(solver.Pointer, out var history)) return;
            var current = history.Current;
            current.Clear();
            history.Cells.Clear();
            var handles = ObiColliderWorld.GetInstance().colliderHandles;
            int handleCount = handles.Count;
            var simplices = solver.simplices;
            var simplexCounts = solver.simplexCounts;
            var radii = solver.principalRadii;
            var lifetimes = solver.life;
            var matrix = solver.transform.localToWorldMatrix;
            float solverScale = matrix.MultiplyVector(Vector3.right).magnitude;
            int colliderIndex = -1;
            Target target = null;
            Transform transform = null;
            float cellSize = 0;
            for (int i = 0, count = contacts.count; i < count; i++)
            {
                var contact = contacts[i];
                if ((uint)contact.bodyB >= handleCount) continue;
                if (contact.bodyB != colliderIndex)
                {
                    colliderIndex = contact.bodyB;
                    var owner = handles[colliderIndex]?.owner;
                    if (owner == null || !ByCollider.TryGetValue(owner.Pointer, out target) || !target.Visible)
                    {
                        target = null;
                        continue;
                    }
                    transform = target.Source.transform;
                    cellSize = target.Geometry.CellSize;
                }
                if (target == null) continue;
                int start = simplexCounts.GetSimplexStartAndSize(contact.bodyA, out _);
                int index = simplices[start];
                float grain = radii[index].x * solverScale;
                if (contact.distance > grain) continue;
                var particle = (target, index);
                if (current.ContainsKey(particle)) continue;
                var point = matrix.MultiplyPoint3x4((Vector3)contact.pointB);
                var local = transform.InverseTransformPoint(point);
                float life = lifetimes[index];
                var key = (target, Vector3Int.FloorToInt(local / cellSize / .32f));
                history.Cells.TryGetValue(key, out var cell);
                float step = TrailPhysics.StrokeRadius(grain);
                bool continuing = history.Previous.TryGetValue(particle, out var previous) && life <= previous.life;
                float travel = continuing ? transform.TransformVector(local - previous.local).sqrMagnitude : 0;
                if (continuing && travel < step * step)
                {
                    current[particle] = (previous.local, life);
                }
                else
                {
                    current[particle] = (local, life);
                    cell.Fresh += local;
                    cell.NewCount++;
                }
                history.Cells[key] = cell;
            }
            QueueStrokes(history);
            history.Current = history.Previous;
            history.Previous = current;
        }
        catch (Exception ex) { Plugin.Error("Obi surface contact", ex); }
    }
    private static void QueueStrokes(ContactHistory history)
    {
        foreach (var (key, cell) in history.Cells)
        {
            if (cell.NewCount == 0) continue;
            Hits.Add(new(key.target, cell.Fresh / cell.NewCount, Mathf.Min(1, .16f * cell.NewCount)));
        }
    }
    internal static void Tick()
    {
        if (!Plugin.ParticlesActive) return;
        if (!Plugin.HairFlow.Value) { if (Items.Count + Solvers.Count + Saved.Count > 0) Clear(); return; }
        deadSolvers.Clear(); liveBounds.Clear(); participants.Clear();
        bool alwaysOn = ObiCollisionMode.AlwaysOn;
        bool haveLive = false;
        foreach (var pair in Solvers)
        {
            var solver = pair.Value.Solver;
            if (solver == null) { deadSolvers.Add(pair.Key); continue; }
            if (!solver.isActiveAndEnabled) continue;
            haveLive = true;
            if (solver.activeParticleCount > 0) liveBounds.Add(solver.bounds);
        }
        foreach (var dead in deadSolvers) Solvers.Remove(dead);
        var cast = HScene.Instance?.Actors;
        if (haveLive && cast != null)
            foreach (var actor in cast)
                if (actor?.Human != null && actor.Active) participants.Add(actor.Human.Pointer);
        // Pre-position colliders for H participants. In the world, only update
        // colliders near simulated liquid, including solvers carried out of H.
        foreach (var item in Items.Values)
        {
            bool inCast = item.Person.Human != null && participants.Contains(item.Person.Human.Pointer);
            foreach (var target in item.Targets)
                try
                {
                    bool near = inCast || alwaysOn;
                    if (!near && target.Source != null && liveBounds.Count > 0)
                    {
                        var bounds = target.Source.bounds;
                        foreach (var liquid in liveBounds) if (liquid.Intersects(bounds)) { near = true; break; }
                    }
                    target.Update(near);
                }
                catch (Exception ex) { target.Failed = true; target.Dispose(); Plugin.Error("Surface " + target.Key, ex); }
        }
        foreach (var hit in Hits)
        {
            var target = hit.Target;
            if (!target.Visible || target.Geometry == null) continue;
            try
            {
                var transform = target.Source.transform;
                PaintArea(target, transform.TransformPoint(hit.To), hit.Amount, false);
            }
            catch (Exception ex) { Plugin.Error("Paint contact " + target.Key, ex); }
        }
        Hits.Clear();
    }
    internal static void Suspend()
    {
        Hits.Clear();
        foreach (var item in Items.Values)
            foreach (var target in item.Targets)
            {
                if (target.ContactObject != null) target.ContactObject.SetActive(false);
                target.Layer?.Show(false);
            }
    }
    internal static void Wash(PersonState person)
    {
        Hits.RemoveAll(hit => hit.Target.Person == person);
        foreach (var item in Items.Values)
            if (item.Person == person)
                foreach (var target in item.Targets) target.ClearLayer();

        string prefix = person.Key + "/";
        foreach (var key in Saved.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            Discard(Saved[key]);
            Saved.Remove(key);
            ExitLayers.Remove(key);
        }
    }
    internal static void BeforeRelease(FFCanvas canvas)
    {
        if (ByCanvas.TryGetValue(canvas.Pointer, out var target))
        {
            target.Snapshot();
            if (target.Layer?.Texture != null) TextureCopy.Unbind(target.Layer.Texture);
        }
    }
    internal static void BeforeInitialize(FFCanvas canvas)
    {
        if (ByCanvas.TryGetValue(canvas.Pointer, out var t) && t.Layer?.Texture != null && canvas.TextureChannels != null &&
            canvas.TextureChannels.TryGetValue((TextureChannel)t.Layer.Effect.TextureChannelReference, out var live) && live == t.Layer.Texture)
            t.Snapshot();
    }
    internal static void AfterInitialize(FFCanvas canvas)
    {
        if (Plugin.Keep && !Runtime.Transitioning && ByCanvas.TryGetValue(canvas.Pointer, out var t) && !ExitLayers.Contains(t.Key))
            t.RestoreSaved();
    }
    private static void Discard(RenderTexture texture)
    {
        if (texture == null) return;
        TextureCopy.Unbind(texture); texture.Release(); Object.Destroy(texture);
    }
    internal static void Clear()
    {
        foreach (var h in Solvers.Values) if (h.Solver != null) h.Solver.remove_OnCollision(Handler);
        Solvers.Clear(); Hits.Clear();
        foreach (var item in Items.Values) foreach (var target in item.Targets) target.Dispose();
        Items.Clear(); StrandRenderers.Clear(); ByCollider.Clear(); ByCanvas.Clear();
        foreach (var saved in Saved.Values) Discard(saved);
        Saved.Clear(); ExitLayers.Clear();
    }
}
