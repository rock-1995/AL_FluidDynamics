using UnityEngine;
using UnityEngine.Rendering;

namespace AL_FluidDynamics;

// Only look up shaders registered in the current player. Materials belong
// to the plugin or the pass instance, never to the shared AL asset.
internal static class FluidShader
{
    internal static Shader Find(bool original)
    {
        string name = original ? "AL/Obi" : "Universal Render Pipeline/Lit";
        var shader = Shader.Find(name);
        if (shader == null || !shader.isSupported) throw new InvalidOperationException("Unavailable shader " + name);
        return shader;
    }

    internal static void Transparent(Material material)
    {
        material.SetOverrideTag("RenderType", "Transparent");
        material.renderQueue = 3000;
        material.SetFloat("_Surface", 1f);
        material.SetFloat("_Blend", 0f);
        material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
        material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
        material.SetInt("_SrcBlendAlpha", (int)BlendMode.One);
        material.SetInt("_DstBlendAlpha", (int)BlendMode.OneMinusSrcAlpha);
        material.SetInt("_ZWrite", 0);
        material.SetInt("_Cull", (int)CullMode.Back);
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.DisableKeyword("_ALPHATEST_ON");
        material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        material.SetShaderPassEnabled("DepthOnly", false);
        material.SetShaderPassEnabled("DepthNormalsOnly", false);
        material.SetShaderPassEnabled("MotionVectors", false);
    }

    internal static void Tint(Material material, Color tint, float gloss, float reflection)
    {
        material.SetColor("_BaseColor", tint);
        material.SetFloat("_Smoothness", Math.Clamp(.46f + gloss * .054f, 0, 1));
        material.SetFloat("_Metallic", .08f * reflection);
        material.SetFloat("_EnvironmentReflections", reflection > 0 ? 1f : 0f);
        if (reflection <= 0) material.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
        else material.DisableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
        if (gloss <= 0) material.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
        else material.DisableKeyword("_SPECULARHIGHLIGHTS_OFF");
    }
}
