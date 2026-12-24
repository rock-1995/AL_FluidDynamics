using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace AL_FluidDynamics;

internal static class StrandOptics
{
    private static Shader shader;
    private static Material surface;
    private static bool failed, sampleScene, refracting;
    internal static bool Active { get; set; }

    internal static void Install(Harmony harmony)
    {
        try
        {
            var init = AccessTools.Method(typeof(UniversalRenderPipeline), "InitializeAdditionalCameraData",
                new[] { typeof(Camera), typeof(UniversalAdditionalCameraData), typeof(bool), typeof(bool), typeof(UniversalCameraData) });
            if (init == null) throw new MissingMethodException("UniversalRenderPipeline.InitializeAdditionalCameraData");
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(StrandOptics), nameof(PrepareCamera)));
        }
        catch (Exception ex)
        {
            Plugin.Error("Strand refraction unavailable, using reflection and tint", ex);
        }
    }

    // Only the transient per-camera frame data is changed. The URP asset and
    // the camera's saved override stay untouched, even if rendering is aborted.
    private static void PrepareCamera(Camera __0, UniversalCameraData __4)
    {
        if (!Active || !refracting || surface == null || __0 == null || (__0.cullingMask & 1) == 0) return;
        try
        {
            bool available = __4 != null && __4.renderType == CameraRenderType.Base && !__4.isPreviewCamera;
            if (available && !__4.requiresOpaqueTexture) __4.requiresOpaqueTexture = true;
            SetScene(available);
        }
        catch (Exception ex)
        {
            SetScene(false);
            Plugin.Error("Strand camera color", ex);
        }
    }

    private static void SetScene(bool available)
    {
        if (sampleScene == available) return;
        surface.SetVector("_StrandScene", new Vector4(available ? 1f : 0f, 0, 0, 0));
        sampleScene = available;
    }

    private static Shader LoadShader()
    {
        using var stream = typeof(StrandOptics).Assembly.GetManifestResourceStream("AL_FluidDynamics.StrandD.bundle")
            ?? throw new InvalidOperationException("Missing StrandD.bundle");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var bundle = AssetBundle.LoadFromMemory(bytes.ToArray());
        if (bundle == null) throw new InvalidOperationException("Unable to load StrandD.bundle");
        try
        {
            var asset = bundle.LoadAsset("assets/strandd.shader", Il2CppType.Of<Shader>());
            var loaded = asset?.TryCast<Shader>();
            if (loaded == null || !loaded.isSupported)
                throw new InvalidOperationException("Unsupported strand shader");
            loaded.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return loaded;
        }
        finally { bundle.Unload(false); }
    }

    internal static Material Get(bool refresh, float whiteTransparency, float transparency, float highlight, float length)
    {
        if (failed) return null;
        try
        {
            if (surface == null)
            {
                if (shader == null) shader = LoadShader();
                surface = new Material(shader)
                {
                    name = "AL strand optics", hideFlags = HideFlags.HideAndDontSave, renderQueue = 3000
                };
                surface.SetVector("_StrandScene", Vector4.zero);
                sampleScene = false;
                refresh = true;
                Plugin.Trace("Loaded strand optics shader.");
            }
            if (refresh)
            {
                // Keep the existing controls and calibrate their saved defaults
                // to the clear material. The white slider only affects scattering.
                float strength = (100f - transparency) / (100f - 17.90393f);
                surface.SetVector("_StrandColor", new Vector4(.62f, .8f, .86f, .06f));
                surface.SetVector("_StrandWhite", new Vector4(1, 1, 1, (100f - whiteTransparency) / 100f));
                surface.SetVector("_StrandOptics", new Vector4(.033f * (length / .01f), highlight / 4.934498f,
                    Math.Min(1, strength), Math.Max(1, strength)));
                refracting = length > 0;
                if (!refracting) SetScene(false);
            }
            return surface;
        }
        catch (Exception ex)
        {
            failed = true;
            Plugin.Error("Strand optics unavailable, using the previous highlight profile", ex);
            return null;
        }
    }

    internal static void Clear()
    {
        Active = false;
        if (surface != null) Object.Destroy(surface);
        surface = null;
    }
}
