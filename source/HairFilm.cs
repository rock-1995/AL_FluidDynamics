using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

internal sealed class HairFilm : IDisposable
{
    private static Shader shader;
    private readonly Material prepare, color, skip;
    private readonly SkinnedMeshRenderer skin;
    private Renderer draw;
    private RenderTexture liquid;
    private readonly RenderTexture coverage;
    internal readonly RenderTexture Display;
    private readonly int shapes;
    private int lastFrame = -1;
    private float lastOpacity = -1;

    internal HairFilm(Renderer source, GameObject holder, bool[] paintSlots, RenderTexture liquid)
    {
        this.liquid = liquid;
        try
        {
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null || !shader.isSupported)
                throw new InvalidOperationException("The player's URP Unlit shader is unavailable for hair liquid.");

            // FluidFlow stores thickness in alpha and overlapping marks can
            // exceed one. Clamp via a normalized target before scaling opacity.
            coverage = Target("Hair liquid coverage");
            if (paintSlots.Any(p => !p))
            {
                // Native slots read _FluidTex directly and have no film tint.
                Display = Target("Hair liquid visibility");
                prepare = Pass("Hair liquid opacity", coverage, false);
            }
            else Display = coverage;
            if (!paintSlots.Any(p => p)) return;

            color = Pass("Hair liquid color", coverage, true);
            skin = source.TryCast<SkinnedMeshRenderer>();
            var mesh = skin != null ? skin.sharedMesh : source.GetComponent<MeshFilter>().sharedMesh;
            shapes = skin != null ? mesh.blendShapeCount : 0;
            if (paintSlots.Any(p => !p))
            {
                skip = Pass("Skip native liquid slot", SurfaceCanvas.Blank(), true);
                skip.SetColor("_BaseColor", Color.clear);
                skip.SetShaderPassEnabled("UniversalForward", false);
                skip.SetShaderPassEnabled("SRPDefaultUnlit", false);
            }
            AddRenderer(holder, source, mesh, paintSlots.Select(p => p ? color : skip).ToArray());
        }
        catch { Dispose(); throw; }
    }

    private RenderTexture Target(string name)
    {
        var target = new RenderTexture(liquid.width, liquid.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
        {
            name = name, hideFlags = HideFlags.DontUnloadUnusedAsset, useMipMap = true,
            autoGenerateMips = true, filterMode = FilterMode.Trilinear, wrapMode = liquid.wrapMode
        };
        target.Create();
        return target;
    }

    private static Material Pass(string name, Texture map, bool blend)
    {
        var material = new Material(shader) { name = name, renderQueue = 3002, hideFlags = HideFlags.DontUnloadUnusedAsset };
        material.SetTexture("_BaseMap", map);
        material.SetOverrideTag("RenderType", "Transparent");
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.SetFloat("_Surface", 1f);
        material.SetFloat("_ZWrite", 0f);
        material.SetFloat("_Cull", (float)(blend ? CullMode.Back : CullMode.Off));
        material.SetFloat("_SrcBlend", (float)(blend ? BlendMode.SrcAlpha : BlendMode.One));
        material.SetFloat("_DstBlend", (float)(blend ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
        material.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
        material.SetFloat("_DstBlendAlpha", (float)(blend ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
        material.SetShaderPassEnabled("DepthOnly", false);
        material.SetShaderPassEnabled("DepthNormalsOnly", false);
        material.SetShaderPassEnabled("ShadowCaster", false);
        return material;
    }

    private void AddRenderer(GameObject holder, Renderer source, Mesh mesh, Material[] materials)
    {
        var go = new GameObject("FluidDynamics hair film") { layer = source.gameObject.layer };
        go.transform.SetParent(holder.transform, false);
        if (skin != null)
        {
            var r = go.AddComponent<SkinnedMeshRenderer>();
            r.sharedMesh = mesh;
            r.bones = skin.bones;
            r.rootBone = skin.rootBone;
            r.quality = skin.quality;
            r.localBounds = skin.localBounds;
            r.updateWhenOffscreen = skin.updateWhenOffscreen;
            draw = r;
        }
        else
        {
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            draw = go.AddComponent<MeshRenderer>();
        }
        draw.sharedMaterials = materials;
        draw.shadowCastingMode = ShadowCastingMode.Off;
        draw.receiveShadows = false;
        draw.sortingLayerID = source.sortingLayerID;
        draw.lightProbeUsage = LightProbeUsage.Off;
        draw.reflectionProbeUsage = ReflectionProbeUsage.Off;
    }

    internal void SetQueues(int depthQueue, int colorQueue)
    {
        if (color != null) color.renderQueue = colorQueue;
    }

    internal void Refresh()
    {
        float opacity = Plugin.HairOpacity.Value;
        if (lastOpacity != opacity)
        {
            if (prepare != null) prepare.SetColor("_BaseColor", new Color(1, 1, 1, opacity));
            if (color != null) color.SetColor("_BaseColor", new Color(.92f, .94f, .97f, opacity));
            if (draw != null) draw.enabled = opacity > 0;
        }
        else if (opacity == 0 || lastFrame == Time.frameCount) return;
        lastOpacity = opacity;
        lastFrame = Time.frameCount;
        if (opacity == 0)
        {
            var active = RenderTexture.active;
            try { Graphics.Blit(SurfaceCanvas.Blank(), Display); }
            finally { RenderTexture.active = active; }
            return;
        }
        TextureCopy.Copy(liquid, coverage);
        if (prepare != null)
        {
            var previous = RenderTexture.active;
            try { Graphics.Blit(coverage, Display, prepare, 0); }
            finally { RenderTexture.active = previous; }
        }
        if (shapes == 0) return;
        var target = draw.Cast<SkinnedMeshRenderer>();
        for (int i = 0; i < shapes; i++)
            target.SetBlendShapeWeight(i, skin.GetBlendShapeWeight(i));
    }
    internal void Bind(RenderTexture source)
    {
        liquid = source;
        lastFrame = -1;
    }

    public void Dispose()
    {
        if (draw != null) { draw.enabled = false; Object.Destroy(draw.gameObject); }
        if (Display != null && Display != coverage) { TextureCopy.Unbind(Display); Display.Release(); Object.Destroy(Display); }
        if (coverage != null) { TextureCopy.Unbind(coverage); coverage.Release(); Object.Destroy(coverage); }
        if (prepare != null) Object.Destroy(prepare);
        if (color != null) Object.Destroy(color);
        if (skip != null) Object.Destroy(skip);
    }
}
