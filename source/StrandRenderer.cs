using System.Runtime.InteropServices;
using BepInEx.Configuration;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using N2 = System.Numerics.Vector2;
using N3 = System.Numerics.Vector3;
using N4 = System.Numerics.Vector4;

namespace AL_FluidDynamics;

// One dynamic mesh and one submission for all visible fragments. This does
// not register a mesher, a camera pass or an actor with the particle solver.
internal static class StrandRenderer
{
    private static readonly StrandGeometry geometry = new();
    private static Mesh mesh;
    private static MeshRenderer draw;
    private static Material particle, reflection;
    private static Shader unlitShader, nativeShader;
    private static Texture2D profile;
    private static Il2CppStructArray<Color32> texels;
    private static Il2CppStructArray<Vector2> uv;
    private static Il2CppSystem.Action<ScriptableRenderContext, Camera> onCamera;
    private static Il2CppStructArray<Vector3> vertices, normals;
    private static Il2CppStructArray<Vector4> tangents;
    private static Il2CppStructArray<int> indices;
    private static ConfigEntry<int> sides, samples;
    private static ConfigEntry<float> width, anchor, tip, thinning, variation, noiseMin, noiseMax;
    private static ConfigEntry<float> amplitude, frequency, wavelength, lifetime, gloss, refraction, whiteTransparency;
    private static ConfigEntry<bool> nativeRefraction;
    private static bool needsAppearance;
    private static bool useProfile;

    internal static void Configure(ConfigFile config)
    {
        const string group = "12 Strand appearance";
        int order = 1000;
        ConfigEntry<T> Range<T>(string key, T initial, T min, T max, string label, string text)
            where T : IComparable =>
            config.Bind(group, key, initial, NumericInput.Describe(key, label, order--, text, new AcceptableValueRange<T>(min, max)));

        width = Range("VisualWidthScale", 1f, .05f, 5f, "Width multiplier", "Scale the visible diameter of strands and drops. Volume and collision radius stay the same.");
        anchor = Range("VisualAnchorBulge", 2f, 1f, 5f, "Attachment width multiplier", "Set the width at outlets and surface contacts relative to the middle of a strand.");
        tip = Range("VisualTipBulge", 2f, 1f, 5f, "Tip width multiplier", "Set the width of a rounded free end relative to the middle of a strand.");
        thinning = Range("VisualStretchThinning", .3f, 0f, 2f, "Stretch thinning exponent", "Increase to make stretched sections thinner. At 0, volume and length alone determine width.");
        variation = Range("VisualWidthVariation", .35f, 0f, .95f, "Width variation", "Vary the width along each strand. Set to 0 for uniform width.");
        noiseMin = Range("WidthNoiseMinCm", 2f, .1f, 50f, "Minimum variation spacing (cm)", "Each strand uses a random spacing between the minimum and maximum. Set both to the same value for consistent spacing.");
        noiseMax = Range("WidthNoiseMaxCm", 8f, .1f, 50f, "Maximum variation spacing (cm)", "Larger spacing produces more gradual changes in width.");
        amplitude = Range("VisualWobbleAmplitudeCm", 2.074236f, 0f, 5f, "Wobble amplitude (cm)", "Set the sideways movement of newly emitted strands. Attached points stay in place.");
        frequency = Range("VisualWobbleFrequency", 4f, 0f, 30f, "Wobble frequency (Hz)", "Set the number of cycles per second.");
        wavelength = Range("VisualWobbleWavelengthCm", 4f, .1f, 50f, "Wobble wavelength (cm)", "Set the distance between successive peaks along a strand.");
        lifetime = Range("VisualWobbleLifetime", .25f, 0f, 3f, "Wobble duration (s)", "Set how long each new point wobbles. Set to 0 to disable wobble.");
        whiteTransparency = Range("WhiteTransparencyPercent", 0f, 0f, 100f, "White transparency (%)", "Thick drops appear whiter than thin strands. Set to 0 for maximum white or 100 for clear fluid with reflections and refraction. Group 04 has its own white transparency.");
        gloss = Range("HighlightStrength", 2.5764194f, 0f, 10f, "Highlight strength", "Control the brightness of highlights on strands. Set to 0 to disable highlights.");
        nativeRefraction = config.Bind(group, "NativeRefraction", false, new ConfigDescription(
            "Use the legacy game shader when original appearance is enabled in group 06. This bypasses white transparency. Leave off for adjustable white, reflections and refraction.",
            null, new ConfigurationManagerAttributes { DispName = "Use native refraction", Order = order-- }));
        refraction = Range("RefractionLength", .1f, 0f, .1f, "Refraction strength", "Control background distortion. Set to 0 to retain reflections without sampling the background in the new strand material.");
        samples = Range("RenderSamples", 32, 2, 128, "Samples per strand", "Set the target number of cross sections. Short strands use fewer samples and retain every simulation point.");
        sides = Range("TubeSides", 8, 4, 24, "Sides per cross section", "More sides give strands a rounder outline and increase the triangle count.");
        whiteTransparency.SettingChanged += Refresh;
        StrandConfig.LeakWhiteTransparency.SettingChanged += Refresh;
        gloss.SettingChanged += Refresh;
        nativeRefraction.SettingChanged += Refresh;
        refraction.SettingChanged += Refresh;
        SlimeMaterial.Transparency.SettingChanged += Refresh;
        SlimeMaterial.OriginalAppearance.SettingChanged += Refresh;
        SlimeMaterial.Mirror.SettingChanged += Refresh;
        SlimeMaterial.MirrorStrength.SettingChanged += Refresh;
        needsAppearance = true;
    }

    private static void Refresh(object sender, EventArgs args) => needsAppearance = true;

    private static StrandStyle OrdinaryStyle() =>
        new StrandStyle
        {
            Width = width.Value, Anchor = anchor.Value, Tip = tip.Value, Thinning = thinning.Value,
            Variation = variation.Value, NoiseMin = .01f * noiseMin.Value, NoiseMax = .01f * noiseMax.Value,
            Amplitude = .01f * amplitude.Value, Wavelength = .01f * wavelength.Value,
            Frequency = frequency.Value, Lifetime = lifetime.Value, Sides = sides.Value, Samples = samples.Value
        };

    internal static void Begin() => geometry.Begin(OrdinaryStyle());

    internal static void Add(StrandSolver solver, float fade = 1f, float whiteOpacity = -1)
    {
        // The shared water material defaults to clear. Preserve the existing
        // shot tint explicitly in the vertex channel, as for leak deposits.
        if (whiteOpacity < 0 && WaterGunStream.Active)
            whiteOpacity = 1 - .01f * whiteTransparency.Value;
        geometry.Add(solver, fade, whiteOpacity);
    }

    // The ordinary strand renderer is suspended for this entire scene. Reuse
    // its dynamic buffers and force a material refresh when it resumes.
    internal static Material ClearWater(float highlight, float length)
    {
        needsAppearance = true;
        return StrandOptics.Get(true, 100, 17.90393f, highlight, length);
    }

    internal static void DrawWater(WaterJet jet, int tubeSides, float variation, Material clear, PersonState target)
    {
        geometry.Begin(WaterJet.Style(tubeSides, variation));
        geometry.AddWater(jet.Draw);
        if (StrandRuntime.HasGunDeposits) geometry.UseDepositStyle(OrdinaryStyle());
        StrandRuntime.DrawWithWater(jet, target);
        useProfile = false;
        StrandOptics.Active = true;
        End(clear);
    }

    private static Texture2D Profile(bool original)
    {
        const int size = 64;
        if (profile == null)
        {
            profile = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
            {
                name = "AL strand highlights", hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear
            };
            texels = new Il2CppStructArray<Color32>(size * size);
        }
        float mirror = original ? 1f : SlimeMaterial.Mirror.Value ? .01f * SlimeMaterial.MirrorStrength.Value : 0f;
        var pixels = texels.AsSpan();
        float intensity = gloss.Value;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            var rgb = StrandSurface.Shade((2f * x + 1) / size - 1, (2f * y + 1) / size - 1, original, intensity, mirror);
            pixels[y * size + x] = new Color32
            {
                r = (byte)(255 * rgb.X + .5f), g = (byte)(255 * rgb.Y + .5f), b = (byte)(255 * rgb.Z + .5f), a = 255
            };
        }
        profile.SetPixels32(texels);
        profile.Apply(false, false);
        return profile;
    }

    // Both the in-game camera and offscreen cameras need their own view
    // basis. Only UVs change here. Simulation and tessellation run once.
    private static void BeforeCamera(ScriptableRenderContext context, Camera camera)
    {
        if (!useProfile || draw == null || !draw.enabled || camera == null || (camera.cullingMask & 1) == 0) return;
        int n = geometry.Vertices;
        if (n == 0 || mesh == null || mesh.vertexCount != n) return;
        var eye = camera.transform;
        var local = draw.transform;
        var right = local.InverseTransformDirection(eye.right);
        var up = local.InverseTransformDirection(eye.up);
        StrandSurface.Project(geometry.Normals.AsSpan(0, n), MemoryMarshal.Cast<Vector2, N2>(uv.AsSpan()),
            new N3(right.x, right.y, right.z), new N3(up.x, up.y, up.z));
        mesh.SetUVs(0, uv, 0, n);
    }

    private static Material Appearance()
    {
        bool original = SlimeMaterial.OriginalAppearance.Value;
        bool native = original && nativeRefraction.Value;
        StrandOptics.Active = false;
        if (!native)
        {
            var optics = StrandOptics.Get(needsAppearance, whiteTransparency.Value, SlimeMaterial.Transparency.Value,
                gloss.Value, refraction.Value);
            if (optics != null)
            {
                needsAppearance = useProfile = false;
                StrandOptics.Active = true;
                return optics;
            }
        }
        useProfile = !native;
        ref Material selected = ref (original ? ref reflection : ref particle);
        ref Shader shader = ref (native ? ref nativeShader : ref unlitShader);
        if (shader == null)
        {
            shader = native ? FluidShader.Find(true) : Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null || !shader.isSupported) throw new InvalidOperationException("Unavailable strand surface shader.");
        }
        if (selected == null || selected.shader != shader)
        {
            if (selected != null) Object.Destroy(selected);
            selected = new Material(shader)
            {
                name = "AL strand fluid", hideFlags = HideFlags.HideAndDontSave, renderQueue = 3000
            };
            selected.SetOverrideTag("RenderType", "Transparent");
            if (native)
            {
                // Match AL's regular fluid palette. The tube already supplies
                // geometric normals, so no simulation normal texture is needed.
                selected.EnableKeyword("_FRESNELON_ON");
                selected.EnableKeyword("_ZWRITEMODE_ON");
                selected.SetFloat("_CullMode", 2f);
                selected.SetFloat("_ZWriteMode", 1f);
                selected.SetFloat("_NormalScale", 0f);
                selected.SetColor("_FluidShadowColor", new Color(.487807f, .54717f, .54717f, 1));
                selected.SetFloat("_FluidShadowPower", .2f);
                selected.SetColor("_FluidRimlightColor", new Color(.703665f, .783246f, .8f, 1));
                selected.SetFloat("_FluidRimlightPower", .5f);
                selected.SetColor("_FluidHighlightColor", new Color(1f, 1f, 1f, 0f));
            }
            else FluidShader.Transparent(selected);
            needsAppearance = true;
        }
        if (needsAppearance)
        {
            float opacity = 1f - .01f * SlimeMaterial.Transparency.Value;
            if (native)
            {
                selected.SetColor("_FluidColor", new Color(.7f, .7f, .7f, opacity));
                selected.SetFloat("_FluidHighlightPower", .36f * gloss.Value);
                selected.SetFloat("_RefractLength", refraction.Value);
            }
            else
            {
                selected.SetTexture("_BaseMap", Profile(original));
                selected.SetColor("_BaseColor", new Color(1, 1, 1, opacity));
            }
            needsAppearance = false;
        }
        return selected;
    }

    internal static void Hide()
    {
        StrandOptics.Active = false;
        if (draw != null && draw.enabled) draw.enabled = false;
    }

    internal static void End(Material water = null)
    {
        geometry.Finish();
        int n = geometry.Vertices, count = geometry.Count;
        if (count == 0 || (water == null && SlimeMaterial.Transparency.Value >= 100)) { Hide(); return; }
        if (mesh == null)
        {
            mesh = new Mesh { name = "AL liquid strands", hideFlags = HideFlags.HideAndDontSave, indexFormat = IndexFormat.UInt32 };
            mesh.MarkDynamic();
        }
        if (vertices == null || vertices.Length < n)
        {
            vertices = new Il2CppStructArray<Vector3>(geometry.Positions.Length);
            normals = new Il2CppStructArray<Vector3>(geometry.Positions.Length);
            tangents = new Il2CppStructArray<Vector4>(geometry.Positions.Length);
            uv = new Il2CppStructArray<Vector2>(geometry.Positions.Length);
        }
        if (indices == null || indices.Length < count)
            indices = new Il2CppStructArray<int>(geometry.Indices.Length);
        // The interop constructors for Unity vectors call into IL2CPP. Copy
        // complete blittable channels instead of crossing once per vertex.
        geometry.Positions.AsSpan(0, n).CopyTo(MemoryMarshal.Cast<Vector3, N3>(vertices.AsSpan()));
        geometry.Normals.AsSpan(0, n).CopyTo(MemoryMarshal.Cast<Vector3, N3>(normals.AsSpan()));
        geometry.Tangents.AsSpan(0, n).CopyTo(MemoryMarshal.Cast<Vector4, N4>(tangents.AsSpan()));
        geometry.Indices.AsSpan(0, count).CopyTo(indices.AsSpan());
        mesh.Clear(true);
        mesh.SetVertices(vertices, 0, n);
        mesh.SetNormals(normals, 0, n);
        mesh.SetTangents(tangents, 0, n);
        mesh.SetTriangles(indices, 0, count, 0, true, 0);
        if (draw == null)
        {
            var go = new GameObject("AL strand surface") { layer = 0 };
            go.transform.SetParent(Runtime.Root, false);
            go.transform.localScale = Vector3.one * StrandRuntime.UnitsPerMetre;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            draw = go.AddComponent<MeshRenderer>();
            draw.lightProbeUsage = LightProbeUsage.Off;
            draw.shadowCastingMode = ShadowCastingMode.On;
        }
        var material = water != null ? water : Appearance();
        if (StrandOptics.Active)
        {
            geometry.CrossSection.AsSpan(0, n).CopyTo(MemoryMarshal.Cast<Vector2, N2>(uv.AsSpan()));
            mesh.SetUVs(0, uv, 0, n);
        }
        if (useProfile && onCamera == null)
        {
            onCamera = (Action<ScriptableRenderContext, Camera>)BeforeCamera;
            RenderPipelineManager.add_beginCameraRendering(onCamera);
        }
        if (draw.sharedMaterial != material) draw.sharedMaterial = material;
        if (!draw.enabled) draw.enabled = true;
    }

    internal static void Clear()
    {
        StrandOptics.Clear();
        if (onCamera != null) RenderPipelineManager.remove_beginCameraRendering(onCamera);
        onCamera = null;
        useProfile = false;
        geometry.Vertices = geometry.Count = 0;
        if (draw != null) { draw.enabled = false; Object.Destroy(draw.gameObject); }
        draw = null;
        if (mesh != null) Object.Destroy(mesh);
        if (particle != null) Object.Destroy(particle);
        if (reflection != null) Object.Destroy(reflection);
        if (profile != null) Object.Destroy(profile);
        profile = null;
        texels = null;
        uv = null;
        mesh = null;
        particle = reflection = null;
        vertices = normals = null;
        tangents = null;
        indices = null;
    }
}
