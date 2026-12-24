using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace AL_FluidDynamics;

// Configuration Manager's built-in range drawer clamps typed values as well
// as slider edits. Keep the two independent for this plugin's entries only.
internal sealed class NumericInput
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly float left, right;
    private string control, editing;
    private object previous;

    private NumericInput(float min, float max) => (left, right) = (min, max);

    // MinValue and MaxValue describe the slider, as in prior releases. The
    // actual domain applies to typed values, config reloads and API writes.
    private sealed class Limits<T> : AcceptableValueRange<T> where T : IComparable
    {
        private readonly AcceptableValueRange<T> domain;

        internal Limits(AcceptableValueRange<T> slider, T min, T max) : base(slider.MinValue, slider.MaxValue)
            => domain = new AcceptableValueRange<T>(min, max);

        public override bool IsValid(object value) =>
            (value is not float f || float.IsFinite(f)) && domain.IsValid(value);

        public override object Clamp(object value)
        {
            if (value is float f && (!float.IsFinite(f) || (f <= 0 && domain.MinValue is float min && min == float.Epsilon)))
                return MinValue;
            return domain.Clamp(value);
        }

        public override string ToDescriptionString() =>
            MinValue.Equals(domain.MinValue) && MaxValue.Equals(domain.MaxValue)
                ? base.ToDescriptionString()
                : FormattableString.Invariant($"# Slider range from {MinValue} to {MaxValue}");
    }

    internal static ConfigDescription Describe(string key, string label, int order, string text, AcceptableValueBase range)
    {
        var tag = new ConfigurationManagerAttributes { DispName = label, Order = order };
        if (range is AcceptableValueRange<float> f)
        {
            // Independent copies in group 04 reuse their source's slider
            // but each field needs its own text buffer and control name.
            tag.CustomDrawer = new NumericInput(f.MinValue, f.MaxValue).Draw;
            (float low, float high) = key switch
            {
                "Gravity" or "LocalOffsetX" or "LocalOffsetY" or "LocalOffsetZ" or
                "PhysicalLocalOffsetX" or "PhysicalLocalOffsetY" or "PhysicalLocalOffsetZ" => (float.MinValue, float.MaxValue),
                "AngleDegrees" => (0f, 180f),
                "WhiteTransparencyPercent" or "TransparencyPercent" or "GaugeThreshold" or
                "SlimeMirrorReflectionStrengthPercent" or "SpeedPercent" => (0f, 100f),
                "Chance" or "QuickBreakChance" or "HairOpacity" or "WetMinimum" or "TransparencyMinimum" or
                "SplitFraction" or "ResidueFraction" or "PoolBeadSpacing" or "VisualWidthVariation" or "WidthVariation" => (0f, 1f),
                "BreakStretchRatioMin" or "BreakStretchRatioMax" => (1f, float.MaxValue),
                "WidthNoiseMinCm" or "WidthNoiseMaxCm" or "VisualWobbleWavelengthCm" or
                "Density" or "RegrownLength" or "EmissionInterval" or "EmissionRatePercent" or "RadiusMm" =>
                    (float.Epsilon, float.MaxValue),
                _ => (0f, float.MaxValue)
            };
            range = new Limits<float>(f, low, high);
        }
        else if (range is AcceptableValueRange<int> i)
        {
            tag.CustomDrawer = new NumericInput(i.MinValue, i.MaxValue).Draw;
            int low = key switch
            {
                "TubeSides" => 3,
                "MaxPointsMin" or "MaxPointsMax" or "RenderSamples" => 2,
                _ => Math.Min(i.MinValue, 1)
            };
            // Even a single drop in StrandGeometry.Tube needs
            // 6*s*(2*ceil(s/4)-1) indices for s >= 8. At 26756 sides
            // that is 2147490072, overflowing the mesh's signed count.
            int high = key switch
            {
                "TubeSides" => 26755,
                "MaxPointsMin" or "MaxPointsMax" => Array.MaxLength,
                _ => int.MaxValue
            };
            range = new Limits<int>(i, low, high);
        }
        return new ConfigDescription(text, range, tag);
    }

    private void Draw(ConfigEntryBase entry)
    {
        var integer = entry as ConfigEntry<int>;
        float current = integer != null ? integer.Value : ((ConfigEntry<float>)entry).Value;
        // An out-of-range value parks the thumb at an endpoint. Only an
        // actual change to that thumb may write a slider value back.
        float thumb = Math.Clamp(current, left, right);
        float next = GUILayout.HorizontalSlider(thumb, left, right, GUILayout.ExpandWidth(true));
        if (next != thumb)
        {
            if (integer != null) integer.Value = (int)MathF.Round(next);
            else ((ConfigEntry<float>)entry).Value = next;
            editing = null;
        }

        control ??= "AL_FluidDynamics/" + entry.Definition.Section + "/" + entry.Definition.Key;
        string shown = editing != null && Equals(previous, entry.BoxedValue)
            ? editing : Convert.ToString(entry.BoxedValue, Culture);
        GUI.SetNextControlName(control);
        string typed = GUILayout.TextField(shown, GUILayout.Width(86));
        if (typed != shown)
        {
            if (integer != null)
            {
                if (int.TryParse(typed, NumberStyles.Integer, Culture, out int i)) integer.Value = i;
            }
            else if (float.TryParse(typed, NumberStyles.Float, Culture, out float f) && float.IsFinite(f))
                ((ConfigEntry<float>)entry).Value = f;
        }
        // Keep partial input such as "-", "0." or "1e-" until focus moves.
        editing = GUI.GetNameOfFocusedControl() == control ? typed : null;
        previous = entry.BoxedValue;
    }
}
