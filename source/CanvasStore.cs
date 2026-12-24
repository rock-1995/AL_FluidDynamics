using Character;
using FluidFlow;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AL_FluidDynamics;

internal static partial class CanvasStore
{
    private sealed class SavedTexture
    {
        internal RenderTexture Texture;
        internal IntPtr AppliedTo;
        internal SavedTexture(RenderTexture source)
        {
            try { Refresh(source); }
            catch { Dispose(); throw; }
        }
        internal void Refresh(RenderTexture source)
        {
            // A repeated save can reuse the backup instead of allocating another GPU texture.
            if (Texture == null || !Texture.IsCreated() || !Texture.descriptor.Equals(source.descriptor))
            {
                Dispose();
                Texture = new RenderTexture(source.descriptor) { name = "FluidDynamics snapshot", hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (!Texture.Create()) throw new InvalidOperationException("Could not allocate fluid texture backup.");
            }
            TextureCopy.Copy(source, Texture);
            AppliedTo = source.Pointer;
        }
        internal void Dispose() { if (Texture != null) { TextureCopy.Unbind(Texture); Texture.Release(); UnityEngine.Object.Destroy(Texture); } }
    }
    private sealed class CanvasState
    {
        internal PersonState Person = null!;
        internal FFCanvas Canvas = null!;
        internal HumanFluidFlow.GroupList.Group Group;
        internal string Key = "";
        internal bool ExitPending;
        internal AL.PropertyData.FFMaterialParameter? ExitMaterial;
        internal readonly Dictionary<string, SavedTexture> Saved = new();
        internal readonly Dictionary<string, IntPtr> LiveTextures = new();
        internal int Discovery;
        internal VisibleSurface.BodySkin Skin;
        internal List<SkinStroke> Strokes;
        private GarmentBinding[] garments;

        // A garment can be rebuilt with a new renderer, or a different item
        // can reuse its canvas and mesh names. Identify the owner once per
        // renderer, outside the per-droplet lookup on subsequent frames.
        internal GarmentBinding GarmentAt(Renderer renderer, int index, int count)
        {
            if (garments == null || garments.Length != count) garments = new GarmentBinding[count];
            ref var binding = ref garments[index];
            if (binding == null || binding.Renderer != renderer.Pointer)
                binding = new GarmentBinding { Renderer = renderer.Pointer };
            // The native canvas may appear before the clothing list. Existing
            // contacts share this record and receive the ID when it arrives.
            if (!binding.Item.HasValue && binding.Checked != Discovery)
            {
                binding.Checked = Discovery;
                binding.Item = GarmentBinding.Find(Person.Human, renderer);
            }
            return binding;
        }
    }

    internal sealed class GarmentBinding
    {
        internal IntPtr Renderer;
        internal int Checked = -1;
        internal (bool Sub, int Slot, int Category, int Id)? Item;

        internal static (bool, int, int, int)? Find(Human human, Renderer renderer)
        {
            var cloth = human.Cloth;
            if (cloth == null) return null;
            var transform = renderer.transform;
            // A subpiece can be a child of the main piece.
            return Match(cloth.ClothesSubs, true) ?? Match(cloth.Clothess, false);

            (bool, int, int, int)? Match(Il2CppReferenceArray<HumanCloth.Clothes> parts, bool sub)
            {
                if (parts == null) return null;
                for (int i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    var root = part?.Obj;
                    if (root == null || !transform.IsChildOf(root.transform)) continue;
                    var info = part.Info;
                    if (info != null) return (sub, i, info.Category, info.Id);
                }
                return null;
            }
        }
    }
    private sealed class EffectState
    {
        internal FFEffects Effect = null!;
        internal PersonState Person = null!;
        internal bool Evaporate, Timeout;
        internal float Amount;
    }
    private static readonly Dictionary<IntPtr, CanvasState> ByCanvas = new();
    private static readonly Dictionary<string, CanvasState> ByKey = new();
    private static readonly Dictionary<IntPtr, EffectState> Effects = new();
    internal static void Discover(PersonState person) => Scan(person, person.Human, false, true);

    internal static void CaptureHExit(PersonState person, Human human)
    {
        try { Scan(person, human, true, false); }
        finally { WearSurfaces.CaptureHExit(person, human); }
    }

    private static string GeometryKey(FFCanvas canvas)
    {
        string geometry = "";
        var surfaces = canvas.Surfaces;
        if (surfaces == null) return geometry;
        for (int s = 0; s < surfaces.Count; s++)
        {
            var surface = surfaces[s];
            var renderer = surface.Renderer;
            var mesh = surface.Mesh;
            geometry += "|" + (renderer != null ? renderer.name : "") + ":" + (mesh != null ? mesh.name : "") + ":" + surface.UVSet;
        }
        return geometry;
    }

    private static void Scan(PersonState person, Human human, bool exiting, bool acceptExit)
    {
        var list = human.FluidFlow?.List;
        if (list == null) return;
        for (int group = 0; group < 3; group++)
        {
            var canvases = list.GetCanvas((HumanFluidFlow.GroupList.Group)group);
            if (canvases == null) continue;
            for (int i = 0; i < canvases.Count; i++)
            {
                var canvas = canvases[i];
                if (canvas == null || !canvas.Initialized) continue;
                string key = person.Key + "/" + group + "/" + i + GeometryKey(canvas);
                if (!ByKey.TryGetValue(key, out var entry))
                    ByKey[key] = entry = new() { Person = person, Canvas = canvas, Key = key, Group = (HumanFluidFlow.GroupList.Group)group };
                else if (entry.Canvas?.Pointer != canvas.Pointer)
                {
                    if (entry.Canvas is not null)
                    {
                        if (entry.Canvas != null && Plugin.Keep && !entry.ExitPending) Capture(entry);
                        ByCanvas.Remove(entry.Canvas.Pointer);
                    }
                    entry.Canvas = canvas;
                    entry.LiveTextures.Clear();
                }
                ByCanvas[canvas.Pointer] = entry;
                entry.Discovery++;
                if (!exiting && entry.Group == HumanFluidFlow.GroupList.Group.Body &&
                    StrandRuntime.Enabled && !human.IsReloading && person.Human.Pointer == human.Pointer)
                {
                    entry.Skin ??= new VisibleSurface.BodySkin();
                    entry.Skin.Observe(canvas, key);
                }
                if (exiting)
                {
                    if (!entry.ExitPending)
                    {
                        Capture(entry);
                        foreach (var saved in entry.Saved.Values) saved.AppliedTo = IntPtr.Zero;
                        entry.ExitPending = entry.Saved.Count != 0;
                        if (entry.ExitPending && human.FileStatus != null)
                            entry.ExitMaterial = ReadMaterial(human, entry.Group);
                    }
                    continue;
                }
                bool ready = Plugin.Keep && !Runtime.Transitioning && !human.IsReloading;
                if (entry.ExitPending)
                {
                    if (!(ready && acceptExit && human.Component.gameObject.activeInHierarchy) || canvas.TextureChannels == null) continue;
                    int allocated = 0;
                    foreach (var pair in canvas.TextureChannels)
                        if (pair.Key != null && pair.Value != null && pair.Value.IsCreated() && entry.Saved.ContainsKey(pair.Key.name)) allocated++;
                    if (allocated != entry.Saved.Count) continue;
                }
                if (ready) Restore(entry);
                if (canvas.TextureChannels != null) foreach (var pair in canvas.TextureChannels)
                    if (pair.Value != null && pair.Key != null)
                    {
                        entry.LiveTextures[pair.Key.name] = pair.Value.Pointer;
                        // Live targets are the authoritative image. Keep GPU backups only while a target is being replaced.
                        if (entry.Saved.TryGetValue(pair.Key.name, out var saved) && saved.AppliedTo == pair.Value.Pointer)
                        { saved.Dispose(); entry.Saved.Remove(pair.Key.name); }
                    }
                if (entry.ExitPending && entry.Saved.Count == 0)
                {
                    RestoreMaterial(human, entry.Group, entry.ExitMaterial);
                    entry.ExitPending = false;
                    entry.ExitMaterial = null;
                }
            }
        }
        var effects = list.GetEffect();
        if (effects == null) return;
        for (int i = 0; i < effects.Count; i++)
        {
            var fx = effects[i];
            if (fx == null || Effects.ContainsKey(fx.Pointer)) continue;
            Effects[fx.Pointer] = new() { Effect = fx, Person = person, Evaporate = fx.UseEvaporation, Amount = fx.EvaporationAmount, Timeout = fx.UseTimeout };
        }
    }
    internal static (bool evaporate, float amount, bool timeout) BaseEvaporation(FFEffects fx) =>
        Effects.TryGetValue(fx.Pointer, out var e) ? (e.Evaporate, e.Amount, e.Timeout) : (fx.UseEvaporation, fx.EvaporationAmount, fx.UseTimeout);
    internal static void ApplyEffect(FFEffects fx)
    {
        if (!Plugin.Active || Runtime.Transitioning || !Effects.TryGetValue(fx.Pointer, out var original)) return;
        float multiplier = Plugin.Evaporation.Value;
        fx.UseEvaporation = original.Evaporate && multiplier > 0;
        fx.EvaporationAmount = original.Amount * multiplier;
        // A longer evaporation time must not be cut short by the original effects timeout.
        fx.UseTimeout = multiplier == 1 && original.Timeout;
    }
    internal static void BeforeNativeParameters(Human human)
    {
        if (!Plugin.Active || human == null) return;
        foreach (var e in Effects.Values)
            if (e.Person.Human.Pointer == human.Pointer && e.Effect != null)
            { e.Effect.UseEvaporation = e.Evaporate; e.Effect.EvaporationAmount = e.Amount; e.Effect.UseTimeout = e.Timeout; }
    }
    internal static void AfterNativeParameters(Human human)
    {
        if (!Plugin.Active || human == null) return;
        var p = Runtime.Register(human);
        if (p.InWater) return;
        Scan(p, human, false, false);
        foreach (var e in Effects.Values)
            if (e.Person == p && e.Effect != null)
            {
                e.Evaporate = e.Effect.UseEvaporation; e.Amount = e.Effect.EvaporationAmount; e.Timeout = e.Effect.UseTimeout;
                if (!Runtime.Transitioning) ApplyEffect(e.Effect);
            }
    }
    internal static void ApplyEffects(PersonState p)
    {
        if (Runtime.Transitioning || p.Human.IsReloading) return;
        foreach (var pair in Effects.ToArray())
        {
            if (pair.Value.Effect == null) { Effects.Remove(pair.Key); continue; }
            if (pair.Value.Person == p) ApplyEffect(pair.Value.Effect);
        }
        // The base game disables this group when leaving H; allow its native updates to continue.
        if (Plugin.Keep) p.Human.FluidFlow?.List?.Enable(true);
    }
    internal static bool Owns(FFCanvas canvas) => ByCanvas.ContainsKey(canvas.Pointer);
    internal static void CaptureBeforeRelease(FFCanvas canvas)
    {
        if (MassageScope.Active) return;
        WearSurfaces.BeforeRelease(canvas);
        if (!ByCanvas.TryGetValue(canvas.Pointer, out var entry)) return;
        try { if (Plugin.Keep && !entry.ExitPending) Capture(entry); }
        finally
        {
            // Restoring the incoming render target is not enough when that target is about to be released.
            if (canvas.TextureChannels != null)
                foreach (var pair in canvas.TextureChannels)
                    if (pair.Value != null) TextureCopy.Unbind(pair.Value);
        }
    }
    internal static void AfterInitialize(FFCanvas canvas)
    {
        if (gunCanvases.TryGetValue(canvas.Pointer, out var gun)) gun.ResetLive();
        if (MassageScope.Active) return;
        WearSurfaces.AfterInitialize(canvas);
        if (Plugin.Keep && !Runtime.Transitioning && ByCanvas.TryGetValue(canvas.Pointer, out var entry) &&
            !entry.ExitPending && !entry.Person.Human.IsReloading) Restore(entry);
    }
    internal static void BeforeInitialize(FFCanvas canvas)
    {
        if (MassageScope.Active) return;
        WearSurfaces.BeforeInitialize(canvas);
        if (!Plugin.Keep || !ByCanvas.TryGetValue(canvas.Pointer, out var entry) || entry.ExitPending || canvas.TextureChannels == null) return;
        // Only snapshot existing rendered textures. Newly allocated blank targets must not overwrite a saved image.
        bool sameTargets = canvas.TextureChannels.Count > 0;
        foreach (var pair in canvas.TextureChannels)
            sameTargets &= pair.Value != null && entry.LiveTextures.TryGetValue(pair.Key.name, out var pointer) && pointer == pair.Value.Pointer;
        if (sameTargets) Capture(entry);
        foreach (var saved in entry.Saved.Values) saved.AppliedTo = IntPtr.Zero;
    }
    private static void Capture(CanvasState entry)
    {
        var canvas = entry.Canvas;
        if (canvas == null || !canvas.Initialized || canvas.TextureChannels == null) return;
        bool diagnostic = Runtime.Ending && Plugin.Debug.Value;
        var timer = diagnostic ? System.Diagnostics.Stopwatch.StartNew() : null;
        if (diagnostic) Plugin.Trace($"H end: canvas snapshot begin, canvas={canvas.Pointer}, channels={canvas.TextureChannels.Count}.");
        foreach (var pair in canvas.TextureChannels)
        {
            if (pair.Value == null || !pair.Value.IsCreated()) continue;
            string channel = pair.Key.name;
            if (diagnostic) Plugin.Trace($"H end: copy channel={channel}, size={pair.Value.width}x{pair.Value.height}.");
            if (entry.Saved.TryGetValue(channel, out var saved)) saved.Refresh(pair.Value);
            else entry.Saved[channel] = new(pair.Value);
        }
        if (diagnostic) Plugin.Trace($"H end: canvas snapshot complete ({timer.ElapsedMilliseconds} ms).");
    }
    private static void Restore(CanvasState entry)
    {
        var canvas = entry.Canvas;
        if (canvas == null || !canvas.Initialized || canvas.TextureChannels == null) return;
        foreach (var pair in canvas.TextureChannels)
        {
            if (pair.Value == null || !pair.Value.IsCreated() || !entry.Saved.TryGetValue(pair.Key.name, out var saved) || saved.AppliedTo == pair.Value.Pointer) continue;
            // A different UV mesh has a different CanvasState.Key and never reaches this copy.
            TextureCopy.Copy(saved.Texture, pair.Value);
            saved.AppliedTo = pair.Value.Pointer;
            canvas.OnTextureChannelUpdated.Invoke(pair.Key);
            if (Plugin.Debug.Value) Plugin.Trace("Restored native texture: " + entry.Key + "/" + pair.Key.name);
        }
    }
    private static AL.PropertyData.FFMaterialParameter ReadMaterial(Human human, HumanFluidFlow.GroupList.Group group)
    {
        var s = group == HumanFluidFlow.GroupList.Group.Cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
        return new AL.PropertyData.FFMaterialParameter {
            Scale = s.Scale, NormalScale = s.NormalScale, NoiseScale = s.NoiseScale, NoiseAmount = s.NoiseAmount,
            ColorScatter = s.ColorScatter, MinColorScale = s.MinColorScale, ShadowPower = s.ShadowPower,
            ShadowSaturation = s.ShadowSaturation, ShadowSize = s.ShadowSize, HighlightPower = s.HighlightPower,
            HighlightSize = s.HighlightSize, Transmittance = s.Transmittance
        };
    }
    private static void RestoreMaterial(Human human, HumanFluidFlow.GroupList.Group group, AL.PropertyData.FFMaterialParameter? saved)
    {
        if (!saved.HasValue || human.FileStatus == null) return;
        bool cloth = group == HumanFluidFlow.GroupList.Group.Cloth;
        var current = cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
        var old = saved.Value;
        if (current.Scale == 0 && current.NormalScale == 0 && current.HighlightSize == 0 &&
            (old.Scale != 0 || old.NormalScale != 0 || old.HighlightSize != 0))
            old.Update(cloth ? human.FluidFlow.Clothes : human.FluidFlow.Skin);
    }
    internal static float RetainedVolume(FFSimulator simulator) => Mathf.Max(simulator.FluidRetainedFlat, simulator.FluidRetainedSteep);
    internal static void CollectStrandSurfaces()
    {
        foreach (var state in ByCanvas.Values)
        {
            var canvas = state.Canvas;
            if (canvas == null || !canvas.Initialized || !StrandCollision.Collectible(state.Person)) continue;
            var surfaces = canvas.Surfaces;
            if (surfaces == null) continue;
            bool cloth = state.Group == HumanFluidFlow.GroupList.Group.Cloth;
            for (int i = 0, count = surfaces.Count; i < count; i++)
            {
                var renderer = surfaces[i].Renderer;
                if (cloth && renderer == null) continue;
                var slot = cloth ? StrandSlot.ForCloth(state.Key, i, state.GarmentAt(renderer, i, count))
                    : new StrandSlot(state.Key, i, state.Group == HumanFluidFlow.GroupList.Group.Body);
                StrandCollision.Add(renderer, state.Person, cloth, slot: slot);
            }
        }
    }

    // Resolve only the original actor and item. VisibleSurface.Rebind then
    // checks the vertex correspondence before transferring a triangle.
    internal readonly record struct StrandSlot(string Key, int Index, bool Body)
    {
        private enum Kind { Skin, Cloth, Hair, Accessory }
        private Kind Surface { get; init; }
        private GarmentBinding Garment { get; init; }
        internal bool Cloth => Surface == Kind.Cloth;
        internal bool Hair => Surface == Kind.Hair;
        internal bool Accessory => Surface == Kind.Accessory;
        internal static StrandSlot ForCloth(string key, int index, GarmentBinding garment) =>
            new(key, index, false) { Surface = Kind.Cloth, Garment = garment };
        internal static StrandSlot ForHair(string key) => new(key, 0, false) { Surface = Kind.Hair };
        internal static StrandSlot ForAccessory(string key) => new(key, 0, false) { Surface = Kind.Accessory };

        internal Renderer Resolve()
        {
            if (Key == null) return null;
            if (Hair) return WearSurfaces.ResolveStrandRenderer(Key);
            if (Accessory) return StrandCollision.ResolveAccessory(Key);
            if (!ByKey.TryGetValue(Key, out var state) ||
                state.Canvas == null || !state.Canvas.Initialized) return null;
            var list = state.Canvas.Surfaces;
            if (list == null || Index >= list.Count) return null;
            var renderer = list[Index].Renderer;
            if (Cloth && (!ByCanvas.TryGetValue(state.Canvas.Pointer, out var current) || current != state ||
                renderer == null || state.GarmentAt(renderer, Index, list.Count).Item != Garment.Item)) return null;
            return renderer;
        }
    }

    private static CanvasState SurfaceState(Renderer renderer)
    {
        foreach (var state in ByCanvas.Values)
        {
            var canvas = state.Canvas;
            if (canvas == null || !canvas.Initialized) continue;
            var surfaces = canvas.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
                if (surfaces[i].Renderer == renderer) return state;
        }
        return null;
    }
    internal static void WetContactAt(Obi.ObiColliderBase owner, Renderer renderer, Vector3 contact,
        Vector3 from, Vector3 center, float radius, bool landed, bool slime)
    {
        var state = SurfaceState(renderer);
        if (state?.Group == HumanFluidFlow.GroupList.Group.Cloth)
        {
            WetContact(renderer, from, center, radius, landed, slime);
            return;
        }
        var person = state?.Person ?? ContactPerson(owner);
        if (person != null) PaintSkin(person, contact, .16f, landed);
    }
    internal static PersonState ContactPerson(Obi.ObiColliderBase owner)
    {
        if (owner == null || WearSurfaces.OwnsHairCollider(owner)) return null;
        var transform = owner.transform;
        var humans = Human._list;
        for (int i = 0; humans != null && i < humans.Count; i++)
        {
            var human = humans[i];
            if (Runtime.Alive(human) && transform.IsChildOf(human.Transform)) return Runtime.Register(human);
        }
        return null;
    }
    internal static bool Clothing(Renderer renderer) => SurfaceState(renderer)?.Group == HumanFluidFlow.GroupList.Group.Cloth;
    internal static void PaintSkin(PersonState person, Vector3 center, float amount, bool landed)
    {
        float radius = Plugin.SkinPaintRadius.Value;
        if (radius <= 0 || !Runtime.Shown(person.Human)) return;
        var human = person.Human;
        EnableSkinPaint(human);
        var sims = human.FluidFlow?.List?.GetSimulator();
        foreach (var entry in Effects.Values)
        {
            if (entry.Person != person) continue;
            var fx = entry.Effect;
            var canvas = fx != null ? fx.GravityMap?.Canvas : null;
            if (canvas == null || !canvas.Initialized || !ByCanvas.TryGetValue(canvas.Pointer, out var state) ||
                (state.Group != HumanFluidFlow.GroupList.Group.Face && state.Group != HumanFluidFlow.GroupList.Group.Body)) continue;
            bool near = false;
            var surfaces = canvas.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                var renderer = surfaces[i].Renderer;
                if (renderer != null && renderer.enabled && !renderer.forceRenderingOff && renderer.gameObject.activeInHierarchy &&
                    renderer.bounds.SqrDistance(center) <= radius * radius) { near = true; break; }
            }
            if (!near) continue;
            var channel = fx.targetTextureChannel ?? (TextureChannel)fx.TextureChannelReference;
            if (channel == null || channel.Identifier != "Fluid") continue;
            float retained = WakeSkinPaint(fx, sims, landed);
            BrushExtension.DrawSphere(canvas, channel, FFBrush.Fluid(Color.white, amount + retained, 1), center, radius, ComponentMask.All);
            fx.ResetTimeout();
        }
    }
    internal static void WetContact(Renderer renderer, Vector3 from, Vector3 center, float radius, bool landed, bool slime)
    {
        if (slime) radius *= Plugin.BodyBrushScale;
        if (radius <= 0) return;
        foreach (var entry in Effects.Values)
        {
            var fx = entry.Effect;
            var canvas = fx != null ? fx.GravityMap?.Canvas : null;
            if (canvas == null || !canvas.Initialized) continue;
            var surfaces = canvas.Surfaces;
            for (int i = 0; i < surfaces.Count; i++)
            {
                if (surfaces[i].Renderer != renderer) continue;
                var channel = fx.targetTextureChannel ?? (TextureChannel)fx.TextureChannelReference;
                if (channel == null || channel.Identifier != "Fluid") break;
                var human = entry.Person.Human;
                if (ByCanvas.TryGetValue(canvas.Pointer, out var state))
                {
                    bool cloth = state.Group == HumanFluidFlow.GroupList.Group.Cloth;
                    var settings = cloth ? human.FileStatus.FFCloth : human.FileStatus.FFSkin;
                    // A world character can receive fluid before any native mode
                    // has initialized its wet material. Use the same game preset.
                    if (settings.Scale == 0 && settings.NormalScale == 0 && settings.HighlightSize == 0)
                    {
                        var preset = AL.PropertyData.Instance._ffMaterial.H[cloth ? 1 : 0];
                        preset.Update(cloth ? human.FluidFlow.Clothes : human.FluidFlow.Skin);
                    }
                }
                var sims = human.FluidFlow?.List?.GetSimulator();
                float retained = 0;
                if (sims != null)
                    for (int j = 0; j < sims.Count; j++)
                    {
                        var sim = sims[j];
                        if (sim == null || sim.GravityMap != fx.GravityMap) continue;
                        if (landed) retained = Math.Max(retained, RetainedVolume(sim));
                        sim.ResetTimeout();
                    }
                // Feed the native gravity map once when a physical drop lands.
                // Sliding paints only the narrow film between measured contacts.
                bool point = from.Equals(center);
                if (!point) BrushExtension.DrawCapsule(canvas, channel, FFBrush.Fluid(Color.white, .16f, 1),
                    from, center, TrailPhysics.StrokeRadius(radius), ComponentMask.All);
                if (point || retained > 0) BrushExtension.DrawSphere(canvas, channel,
                    FFBrush.Fluid(Color.white, retained + (point ? .16f : 0), 1), center, radius, ComponentMask.All);
                fx.ResetTimeout();
                return;
            }
        }
    }
    internal static void RestoreEffects()
    {
        foreach (var e in Effects.Values)
            RestoreEffect(e);
    }
    private static void RestoreEffect(EffectState e)
    {
        if (e.Effect == null) return;
        e.Effect.UseEvaporation = e.Evaporate;
        e.Effect.EvaporationAmount = e.Amount;
        e.Effect.UseTimeout = e.Timeout;
    }
    internal static void ReleasePerson(PersonState p)
    {
        foreach (var item in ByKey.Values.Where(x => x.Person == p).ToArray())
        {
            slides.Remove(item);
            item.Skin?.Clear();
            foreach (var texture in item.Saved.Values) texture.Dispose();
            ByKey.Remove(item.Key);
            foreach (var pointer in ByCanvas.Where(x => ReferenceEquals(x.Value, item)).Select(x => x.Key).ToArray()) ByCanvas.Remove(pointer);
        }
        foreach (var item in Effects.Where(x => x.Value.Person == p).ToArray()) Effects.Remove(item.Key);
    }
    internal static void Wash(PersonState person, List<Human> models)
    {
        var canvases = new Dictionary<IntPtr, FFCanvas>();
        void Add(FFCanvas canvas) { if (canvas != null) canvases[canvas.Pointer] = canvas; }
        foreach (var entry in ByKey.Values)
            if (entry.Person == person) Add(entry.Canvas);
        foreach (var model in models)
        {
            var live = model.FluidFlow?.List?.GetCanvas();
            for (int i = 0; live != null && i < live.Count; i++) Add(live[i]);
        }
        foreach (var effect in Effects.Values)
            if (effect.Person == person) RestoreEffect(effect);
        ReleasePerson(person);

        foreach (var canvas in canvases.Values)
            if (canvas.Initialized) canvas.InitializeTextureChannels();
    }
    internal static void Clear(bool cleanLive)
    {
        LeaveGun();
        ClearSlides();
        foreach (var entry in ByKey.Values)
        {
            entry.Skin?.Clear();
            foreach (var texture in entry.Saved.Values) texture.Dispose();
            entry.Saved.Clear();
            if (cleanLive && entry.Canvas != null && entry.Canvas.Initialized) entry.Canvas.InitializeTextureChannels();
        }
        RestoreEffects(); ByKey.Clear(); ByCanvas.Clear(); Effects.Clear();
    }
    internal static void ClearHuman(Human human)
    {
        var list = human.FluidFlow?.List;
        if (list == null) return;
        for (int group = 0; group < 3; group++)
        {
            var canvases = list.GetCanvas((HumanFluidFlow.GroupList.Group)group);
            if (canvases == null) continue;
            for (int i = 0; i < canvases.Count; i++)
                if (canvases[i] != null && canvases[i].Initialized) canvases[i].InitializeTextureChannels();
        }
    }
}
