using Character;
using FluidFlow;
using HarmonyLib;
using UnityEngine;
using Group = Character.HumanFluidFlow.GroupList.Group;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

internal static partial class CanvasStore
{
    // The existing FF render target stays bound to the renderer and is also
    // the background sampled by AL Expressions. Only native projection,
    // transport and evaporation temporarily address the water layer.
    private sealed class GunCanvas : IDisposable
    {
        internal FFCanvas Canvas;
        internal TextureChannel Channel;
        internal CanvasState Owner;
        internal bool Face, Dirty;
        private RenderTexture source, water, live;

        internal void Bind(FFCanvas canvas, TextureChannel channel, RenderTexture texture, bool face)
        {
            if (source == null)
            {
                var descriptor = texture.descriptor;
                descriptor.colorFormat = RenderTextureFormat.ARGBHalf;
                source = Allocate(descriptor, "original fluid");
                source.filterMode = FilterMode.Point;
                ByCanvas.TryGetValue(canvas.Pointer, out Owner);
                var image = Owner != null && Owner.ExitPending && Owner.Saved.TryGetValue(channel.name, out var saved)
                    ? saved.Texture : texture;
                TextureCopy.Copy(image, source);
            }
            Canvas = canvas;
            Channel = channel;
            Face = face;
            live = texture;
            Dirty = true;
        }

        private static RenderTexture Allocate(RenderTextureDescriptor descriptor, string name)
        {
            var rt = new RenderTexture(descriptor)
            {
                name = "FluidDynamics / " + name,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontUnloadUnusedAsset
            };
            if (rt.Create()) return rt;
            Object.Destroy(rt);
            throw new InvalidOperationException("Could not allocate " + name);
        }

        internal void ResetLive()
        {
            Dirty = true;
            if (Canvas != null && Canvas.TextureChannels != null &&
                Canvas.TextureChannels.TryGetValue(Channel, out var texture) && texture != water)
                live = texture;
        }

        internal bool Borrow(bool hit)
        {
            if (Canvas == null || !Canvas.Initialized || Canvas.TextureChannels == null ||
                !Canvas.TextureChannels.TryGetValue(Channel, out var texture) || texture == null ||
                !texture.IsCreated() || texture == water) return false;
            live = texture;
            if (water == null || !water.IsCreated() || water.width != live.width || water.height != live.height)
            {
                if (!hit) return false;
                DisposeTexture(water);
                water = Allocate(live.descriptor, "gun water");
                water.filterMode = live.filterMode;
                var active = RenderTexture.active;
                try { RenderTexture.active = water; GL.Clear(false, true, Color.clear); }
                finally { RenderTexture.active = active; }
            }
            Canvas.TextureChannels[Channel] = water;
            Dirty = true;
            return true;
        }

        internal void Return()
        {
            if (Canvas != null && Canvas.TextureChannels != null &&
                Canvas.TextureChannels.TryGetValue(Channel, out var current) && current == water)
                Canvas.TextureChannels[Channel] = live;
        }

        internal void Draw(bool closing)
        {
            if (source == null || !source.IsCreated()) return;
            var active = RenderTexture.active;
            try
            {
                if (water != null && water.IsCreated())
                {
                    var pass = GunPass();
                    pass.SetTexture("_GunWater", water);
                    // Negative amounts exist only in the signed snapshot. They
                    // mark washed pixels until the native water has dried.
                    var scratch = RenderTexture.GetTemporary(source.descriptor);
                    try
                    {
                        pass.SetFloat("_GunMode", 0);
                        Graphics.Blit(source, scratch, pass, 0);
                        if (closing)
                        {
                            pass.SetFloat("_GunMode", 3);
                            Graphics.Blit(scratch, source, pass, 0);
                        }
                        else
                        {
                            Graphics.CopyTexture(scratch, source);
                            if (live != null && live.IsCreated())
                            {
                                pass.SetFloat("_GunMode", paintGun ? 1 : 2);
                                Graphics.Blit(source, live, pass, 0);
                            }
                        }
                    }
                    finally
                    {
                        pass.SetTexture("_GunWater", null);
                        RenderTexture.active = active;
                        RenderTexture.ReleaseTemporary(scratch);
                    }
                }
                else if (!closing && live != null && live.IsCreated()) TextureCopy.Copy(source, live);
                if (closing)
                {
                    // The native scene can deactivate a temporary high-detail
                    // model before returning the original model to the map.
                    RestoreTo(Canvas);
                    if (Owner != null)
                    {
                        if (Owner.Canvas != Canvas) RestoreTo(Owner.Canvas);
                        if (Owner.Saved.TryGetValue(Channel.name, out var saved)) saved.Refresh(source);
                        else if ((Owner.Canvas == null || !Owner.Canvas.Initialized) && Plugin.Preserve.Value)
                            Owner.Saved[Channel.name] = new SavedTexture(source);
                    }
                }
                // The expression layer immediately recomposites onto live.
                // It must see this frame's background, including a final wash.
                if (Face && water != null && water.IsCreated() && washTears != null &&
                    gunHuman != null && Canvas != null && gunCanvases.ContainsKey(Canvas.Pointer))
                    try { washTears(gunHuman, water, closing || paintGun); }
                    catch (Exception ex) { Plugin.Error("Rinse expression layer", ex); }
                Dirty = false;
            }
            finally { RenderTexture.active = active; }
        }

        private void RestoreTo(FFCanvas canvas)
        {
            if (canvas == null || !canvas.Initialized || canvas.TextureChannels == null ||
                !canvas.TextureChannels.TryGetValue(Channel, out var rt) || rt == null || !rt.IsCreated()) return;
            TextureCopy.Copy(source, rt);
            canvas.OnTextureChannelUpdated.Invoke(Channel);
        }

        private static void DisposeTexture(RenderTexture rt)
        {
            if (rt == null) return;
            TextureCopy.Unbind(rt);
            rt.Release();
            Object.Destroy(rt);
        }

        public void Dispose()
        {
            DisposeTexture(source);
            DisposeTexture(water);
            source = water = live = null;
        }
    }

    private static Human gunHuman;
    private static bool gunOpen, paintGun;
    private static int gunProjectionFrame = -1;
    private static Material gunPass;
    private static readonly Dictionary<IntPtr, GunCanvas> gunCanvases = new();
    private static readonly Dictionary<string, GunCanvas> gunLayers = new();
    private static readonly List<GunCanvas> borrowed = new();
    private static Action<Human, RenderTexture, bool> washTears;

    private static Material GunPass()
    {
        if (gunPass != null) return gunPass;
        using var stream = typeof(CanvasStore).Assembly.GetManifestResourceStream("AL_FluidDynamics.GunWash.bundle");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var bundle = AssetBundle.LoadFromMemory(bytes.ToArray());
        if (bundle == null) throw new InvalidOperationException("Gun wash shader bundle unavailable.");
        try
        {
            var asset = bundle.LoadAsset("assets/gunwash.shader", Il2CppInterop.Runtime.Il2CppType.Of<Shader>());
            var shader = asset?.TryCast<Shader>();
            if (shader == null || !shader.isSupported) throw new InvalidOperationException("Gun wash shader unsupported.");
            return gunPass = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }
        finally { bundle.Unload(false); }
    }

    internal static void InstallGun(Harmony harmony)
    {
        var restore = new HarmonyMethod(typeof(CanvasStore), nameof(EndGunUpdate));
        harmony.Patch(AccessTools.Method(typeof(FFEffects), nameof(FFEffects.UpdateEffects)),
            prefix: new HarmonyMethod(typeof(CanvasStore), nameof(GunEffects)), finalizer: restore);
        harmony.Patch(AccessTools.Method(typeof(FFSimulator), nameof(FFSimulator.UpdateFluid)),
            prefix: new HarmonyMethod(typeof(CanvasStore), nameof(GunSimulation)), finalizer: restore);
    }

    private static bool GunEffects(FFEffects __instance, out GunCanvas __state)
    {
        __state = null;
        return !gunOpen || UpdateWater(__instance.GravityMap?.Canvas,
            __instance.targetTextureChannel ?? (TextureChannel)__instance.TextureChannelReference, out __state);
    }

    private static bool GunSimulation(FFSimulator __instance, out GunCanvas __state)
    {
        __state = null;
        return !gunOpen || UpdateWater(__instance.GravityMap?.Canvas,
            __instance.targetTextureChannel ?? (TextureChannel)__instance.TextureChannelReference, out __state);
    }

    private static bool UpdateWater(FFCanvas canvas, TextureChannel channel, out GunCanvas state)
    {
        state = null;
        if (canvas == null || channel == null || !gunCanvases.TryGetValue(canvas.Pointer, out var layer) ||
            channel != layer.Channel) return true;
        if (!layer.Borrow(false)) return false;
        state = layer;
        return true;
    }

    private static void EndGunUpdate(GunCanvas __state) => __state?.Return();

    internal static void EnterGun(Human human)
    {
        if (gunOpen) LeaveGun();
        if (!Plugin.Enabled.Value) return;
        gunOpen = true;
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name != "AL_Expressions") continue;
                var method = assembly.GetType("AL_Expressions.WaterWash")?.GetMethod("Apply",
                    new[] { typeof(Human), typeof(RenderTexture), typeof(bool) });
                if (method != null) washTears = method.CreateDelegate<Action<Human, RenderTexture, bool>>();
                break;
            }
            DiscoverGun(human);
        }
        catch (Exception ex) { Plugin.Error("Water gun canvas snapshot", ex); }
    }

    private static void DiscoverGun(Human human)
    {
        if (human == null) return;
        if (gunHuman?.Pointer != human.Pointer) gunCanvases.Clear();
        gunHuman = human;
        var list = human.FluidFlow?.List;
        if (list == null) return;
        for (int group = 0; group < 3; group++)
        {
            var canvases = list.Get((Group)group)?.CanvasList;
            for (int i = 0; canvases != null && i < canvases.Count; i++)
            {
                var canvas = canvases[i];
                if (canvas == null || !canvas.Initialized || gunCanvases.ContainsKey(canvas.Pointer)) continue;
                var channel = (TextureChannel)"Fluid";
                if (canvas.TextureChannels == null || !canvas.TextureChannels.TryGetValue(channel, out var texture) ||
                    texture == null || !texture.IsCreated()) continue;
                string key = group + "/" + i + GeometryKey(canvas);
                if (!gunLayers.TryGetValue(key, out var layer)) gunLayers.Add(key, layer = new());
                if (layer.Canvas is not null) gunCanvases.Remove(layer.Canvas.Pointer);
                layer.Bind(canvas, channel, texture, (Group)group == Group.Face);
                gunCanvases[canvas.Pointer] = layer;
            }
        }
    }

    internal static bool GunDecal(Human human, bool visible)
    {
        if (human == null) return visible;
        if (!gunOpen) EnterGun(human);
        try
        {
            paintGun = visible;
            // A garment may finish loading after the scene snapshot. Bind
            // its live texture before the first projection can reach it.
            if (gunHuman?.Pointer != human.Pointer || gunProjectionFrame != Time.frameCount || gunCanvases.Count == 0)
            {
                DiscoverGun(human);
                gunProjectionFrame = Time.frameCount;
            }
            foreach (var layer in gunCanvases.Values)
                if (layer.Borrow(true)) borrowed.Add(layer);
            return borrowed.Count != 0 || visible;
        }
        catch (Exception ex)
        {
            EndGunDecal();
            Plugin.Error("Water gun projection", ex);
            return visible;
        }
    }

    internal static void EndGunDecal()
    {
        foreach (var layer in borrowed) layer.Return();
        borrowed.Clear();
    }

    internal static void DrawGun()
    {
        if (!gunOpen) return;
        if (!Plugin.Enabled.Value) { LeaveGun(); return; }
        var human = AL.WaterGunScene.Instance?._obiCollision?._human;
        if (human != null) DiscoverGun(human);
        bool refresh = paintGun != WaterGunStream.ShowPaint;
        paintGun = WaterGunStream.ShowPaint;
        foreach (var layer in gunCanvases.Values)
            if (layer.Dirty || refresh) layer.Draw(false);
    }

    internal static void LeaveGun()
    {
        if (!gunOpen) return;
        gunOpen = false;
        EndGunDecal();
        foreach (var layer in gunLayers.Values)
        {
            try { layer.Draw(true); }
            catch (Exception ex) { Plugin.Error("Restore rinsed fluid", ex); }
            finally { layer.Dispose(); }
        }
        gunCanvases.Clear();
        gunLayers.Clear();
        gunHuman = null;
        gunProjectionFrame = -1;
        washTears = null;
        if (gunPass != null) Object.Destroy(gunPass);
        gunPass = null;
    }
}
