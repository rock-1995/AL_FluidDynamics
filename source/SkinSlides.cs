using Character;
using FluidFlow;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

internal sealed partial class VisibleSurface
{
    // The binding already owns the CPU copy of UV0. Use the current pose
    // for the world-to-UV scale, including the shared vertices at body seams.
    internal readonly record struct SkinPoint(N2 UV, N2 Scale);
    internal SkinPoint SkinUV(Vector3 weights) => surface.Project(i, j, k, weights);

    private sealed partial class SurfaceMesh
    {
        internal SkinPoint Project(int i, int j, int k, Vector3 weights)
        {
            var uv = layout.uv;
            if (uv.Length == 0) return default;
            var a = new N2(uv[i].x, uv[i].y);
            var b = new N2(uv[j].x, uv[j].y) - a;
            var c = new N2(uv[k].x, uv[k].y) - a;
            var p = Vertex(i);
            var x = Vertex(j) - p;
            var y = Vertex(k) - p;
            var n = N3.Cross(x, y);
            float area = n.Length();
            if (area == 0) return default;
            var scale = new N2((b.X*y-c.X*x).Length(), (b.Y*y-c.Y*x).Length()) / area;
            return new SkinPoint(a + b * weights.y + c * weights.z, scale);
        }
    }
}

internal static partial class CanvasStore
{
    private static void EnableSkinPaint(Human human)
    {
        var settings = human.FileStatus.FFSkin;
        if (settings.Scale == 0 && settings.NormalScale == 0 && settings.HighlightSize == 0)
            AL.PropertyData.Instance._ffMaterial.H[0].Update(human.FluidFlow.Skin);
    }

    private static float WakeSkinPaint(FFEffects fx, Il2CppSystem.Collections.Generic.List<FFSimulator> sims, bool landed)
    {
        float retained = 0;
        for (int j = 0; sims != null && j < sims.Count; j++)
        {
            var sim = sims[j];
            if (sim == null || sim.GravityMap != fx.GravityMap) continue;
            if (landed) retained = Math.Max(retained, RetainedVolume(sim));
            sim.ResetTimeout();
        }
        return retained;
    }

    private readonly record struct SkinStroke(N2 A, N2 B, N2 Scale);
    private static readonly List<CanvasState> slides = new();

    private static CanvasState SlideTarget(PersonState person, StrandSlot slot)
    {
        if (slot.Key == null || slot.Hair || slot.Cloth || slot.Accessory ||
            !ByKey.TryGetValue(slot.Key, out var state) || state.Person != person) return null;
        return state.Group is HumanFluidFlow.GroupList.Group.Body or HumanFluidFlow.GroupList.Group.Face ? state : null;
    }

    private static void Stroke(CanvasState state, N2 from, N2 to, N2 scale)
    {
        if (scale == default) return;
        state.Strokes ??= new();
        if (state.Strokes.Count == 0) slides.Add(state);
        state.Strokes.Add(new SkinStroke(from, to, scale));
    }

    internal static void QueueSlide(PersonState person, StrandSlot oldSlot, VisibleSurface from, Vector3 weights,
        StrandSlot newSlot, VisibleSurface to, Vector3 delta)
    {
        var first = SlideTarget(person, oldSlot);
        if (first == null) return;
        var last = oldSlot.Key == newSlot.Key ? first : SlideTarget(person, newSlot);
        if (last == null) return;
        var a = from.SkinUV(weights);
        var b = to.SkinUV(to.Weights);
        var d = N2.Abs(b.UV - a.UV);
        var reach = N2.Max(a.Scale, b.Scale) * delta.magnitude;
        // A short transfer across a UV cut or between touching body parts
        // must never draw a line through the unrelated islands in between.
        if (first != last || (from != to && (d.X > reach.X || d.Y > reach.Y)))
        {
            Stroke(first, a.UV, a.UV, a.Scale);
            Stroke(last, b.UV, b.UV, b.Scale);
        }
        else Stroke(first, a.UV, b.UV, (a.Scale + b.Scale) * .5f);
    }

    // One binary mask per batch. Only visit the small boxes containing
    // actual strokes, independent of how many other contacts are resting.
    private static void Raster(Span<byte> mask, int width, int height, SkinStroke stroke, float radius)
    {
        var size = new N2(width, height);
        var a = stroke.A * size - new N2(.5f);
        var b = stroke.B * size - new N2(.5f);
        // Keep sub-pixel tracks connected at the native canvas resolution.
        var r = N2.Max(new N2(.707107f), stroke.Scale * size * radius);
        var min = N2.Max(N2.Zero, N2.Min(a,b) - r);
        var max = N2.Min(size - N2.One, N2.Max(a,b) + r);
        var v = (b-a) / r;
        float len = v.LengthSquared();
        for (int y = (int)MathF.Ceiling(min.Y); y <= max.Y; y++)
        for (int x = (int)MathF.Ceiling(min.X); x <= max.X; x++)
        {
            int index = y * width + x;
            if (mask[index] != 0) continue;
            var q = (new N2(x,y) - a) / r;
            float t = len > 0 ? Math.Clamp(N2.Dot(q,v)/len, 0, 1) : 0;
            if ((q - t*v).LengthSquared() <= 1) mask[index] = 255;
        }
    }

    private static Texture2D upload;
    private static Il2CppStructArray<byte> pixels;
    private static Material stamp, thickness, excludeWet, deposit;

    private static Material SlidePass(BlendMode src, BlendMode dst, float alpha)
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null || !shader.isSupported) throw new InvalidOperationException("URP Unlit unavailable for skin trails.");
        var pass = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        pass.SetOverrideTag("RenderType", "Transparent");
        pass.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        pass.SetFloat("_Surface", 1f);
        pass.SetFloat("_ZWrite", 0f);
        pass.SetFloat("_Cull", (float)CullMode.Off);
        pass.SetFloat("_SrcBlend", (float)src);
        pass.SetFloat("_DstBlend", (float)dst);
        pass.SetFloat("_SrcBlendAlpha", (float)(src == BlendMode.Zero ? BlendMode.Zero : BlendMode.One));
        pass.SetFloat("_DstBlendAlpha", (float)dst);
        pass.SetColor("_BaseColor", new Color(1,1,1,alpha));
        return pass;
    }

    private static void Composite(List<SkinStroke> strokes, RenderTexture liquid)
    {
        int w = liquid.width, h = liquid.height;
        if (upload == null || upload.width != w || upload.height != h)
        {
            if (upload != null) Object.Destroy(upload);
            upload = new Texture2D(w,h,TextureFormat.Alpha8,false,true)
            {
                hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            pixels = new Il2CppStructArray<byte>(w*h);
        }
        var span = pixels.AsSpan();
        span.Clear();
        float radius = Plugin.SkinPaintRadius.Value;
        foreach (var stroke in strokes) Raster(span, w, h, stroke, radius);
        upload.LoadRawTextureData(pixels);
        upload.Apply(false, false);

        // Mask against live thickness, including native hits and marks made
        // before a scene change. No GPU readback or persistent "ever wet" map.
        // Even the smallest positive half-float (2^-24) produces one
        // nonzero byte after scaling. Expand that byte to full coverage.
        if (stamp == null) stamp = SlidePass(BlendMode.Zero, BlendMode.SrcAlpha, 1f);
        if (thickness == null) thickness = SlidePass(BlendMode.One, BlendMode.Zero, 65504f);
        if (excludeWet == null) excludeWet = SlidePass(BlendMode.Zero, BlendMode.OneMinusSrcAlpha, 255f);
        if (deposit == null) deposit = SlidePass(BlendMode.SrcAlpha, BlendMode.One, .16f);
        var active = RenderTexture.active;
        var wet = RenderTexture.GetTemporary(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
        var scratch = RenderTexture.GetTemporary(w,h,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
        try
        {
            wet.filterMode = scratch.filterMode = FilterMode.Point;
            thickness.SetTexture("_BaseMap", liquid);
            Graphics.Blit(liquid, wet, thickness, 0);
            // Alpha8 has no RGB on D3D12. Multiply white by the mask so
            // the final deposit carries the same white dye as a native hit.
            RenderTexture.active = scratch;
            GL.Clear(false, true, Color.white);
            stamp.SetTexture("_BaseMap", upload);
            Graphics.Blit(upload, scratch, stamp, 0);
            excludeWet.SetTexture("_BaseMap", wet);
            Graphics.Blit(wet, scratch, excludeWet, 0);
            deposit.SetTexture("_BaseMap", scratch);
            Graphics.Blit(scratch, liquid, deposit, 0);
        }
        finally
        {
            RenderTexture.active = active;
            thickness.SetTexture("_BaseMap", null);
            excludeWet.SetTexture("_BaseMap", null);
            deposit.SetTexture("_BaseMap", null);
            RenderTexture.ReleaseTemporary(wet);
            RenderTexture.ReleaseTemporary(scratch);
        }
    }

    private static void PaintSlides(CanvasState state)
    {
        var canvas = state.Canvas;
        var human = state.Person.Human;
        if (canvas == null || !canvas.Initialized || !Runtime.Shown(human)) return;
        var channel = (TextureChannel)"Fluid";
        var textures = canvas.TextureChannels;
        if (textures == null || !textures.TryGetValue(channel, out var liquid) || liquid == null) return;
        EnableSkinPaint(human);
        Composite(state.Strokes, liquid);
        canvas.OnTextureChannelUpdated.Invoke(channel);
        foreach (var entry in Effects.Values)
        {
            if (entry.Person != state.Person) continue;
            var fx = entry.Effect;
            if (fx == null || fx.GravityMap?.Canvas != canvas) continue;
            var target = fx.targetTextureChannel ?? (TextureChannel)fx.TextureChannelReference;
            if (target != channel) continue;
            WakeSkinPaint(fx, human.FluidFlow?.List?.GetSimulator(), false);
            fx.ResetTimeout();
        }
    }

    internal static void FlushSlides()
    {
        foreach (var state in slides)
        {
            try { PaintSlides(state); }
            catch (Exception ex) { Plugin.Error("Skin slide paint", ex); }
            finally { state.Strokes.Clear(); }
        }
        slides.Clear();
    }

    private static void ClearSlides()
    {
        slides.Clear();
        if (upload != null) Object.Destroy(upload);
        if (stamp != null) Object.Destroy(stamp);
        if (thickness != null) Object.Destroy(thickness);
        if (excludeWet != null) Object.Destroy(excludeWet);
        if (deposit != null) Object.Destroy(deposit);
        upload = null;
        pixels = null;
        stamp = thickness = excludeWet = deposit = null;
    }
}
