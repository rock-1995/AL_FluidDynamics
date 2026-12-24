using BepInEx.Configuration;

namespace AL_FluidDynamics;

// Configuration Manager reads these optional fields by name.
internal sealed class ConfigurationManagerAttributes
{
    public string DispName;
    public int? Order;
    public bool? Browsable;
    public Action<ConfigEntryBase> CustomDrawer;
}

internal static class Settings
{
    internal const string General = "01 General";
    internal const string Persistence = "02 Persistence and evaporation";
    internal const string Game = "03 Game emission";
    internal const string Residual = "04 Residual leakage";
    internal const string Variation = "05 Emission variation";
    internal const string Appearance = "06 3D fluid";
    internal const string Flow = "07 Surface trails";
    internal const string Arousal = "08 Arousal and clothing wetness";
    internal const string Clothing = Arousal;
    internal const string Diagnostics = "09 Diagnostics";
    private static readonly string[] Groups = { General, Persistence, Game, Residual, Variation, Appearance, Flow, Arousal, Diagnostics,
        "10 Strand simulation", "11 Strand contact", "12 Strand appearance", WaterGunStream.GroupName };
    private static ConfigFile config;
    private static readonly HashSet<ConfigDefinition> existing = new();
    private static readonly Dictionary<int, string> legacySections = new();
    private static int order;
    private static bool autoSave;

    internal static void Configure(ConfigFile file)
    {
        config = file;
        autoSave = config.SaveOnConfigSet;
        config.SaveOnConfigSet = false;
        existing.Clear(); legacySections.Clear(); order = 1000;
        ReadSections();
        try
        {
            Plugin.Enabled = Bind(1, General, "Enabled", true, "Enable plugin",
                "Enable fluid simulation, surface trails, persistence and the water gun replacement. Massage keeps its original effects.");
            StaticStains.Show = Bind(8, General, "ShowStaticSemenTextures", false, "Show static semen stains",
                "Show the game's fixed stains on the face, body and clothing. Turn off to hide existing stains and stop new ones. Dynamic trails remain active.");

            Plugin.Preserve = Bind(2, Persistence, "PreserveUntilTimeChange", true, "Keep surface effects between scenes",
                "Keep stains, fluid trails, skin and clothing wetness, and clothing transparency until the next in-game time period.");
            Plugin.Physics = Bind(2, Persistence, "PreservePhysicalParticles", true, "Keep strands and droplets after H scenes",
                "Requires surface effects to persist between scenes. Strands and droplets continue moving and keep their usual lifetimes.");
            Plugin.Evaporation = Float(3, Persistence, "EvaporationMultiplier", 0, 0, 20, "Surface evaporation multiplier",
                "Scale how fast surface trails evaporate. Use 1 for the game's rate or 0 to stop evaporation. Surface flow and droplet lifetimes stay the same.");

            Plugin.IncludeGameFlows = Bind(9, Game, "Enabled", true, "Handle game emissions",
                "Let the plugin handle external shots, camera pours, spitting and withdrawal. In strand mode, adjust spitting and withdrawal in group 04. Timed leaks have their own switch.");
            Plugin.GameAmount = Float(9, Game, "AmountMultiplier", .50218344f, 0, 5, "Shot amount multiplier",
                "Scale the flow rate of each external shot and camera pour. Set to 0 to stop new sprays. In Obi mode, this scales the particle count.");
            Plugin.GameSpeed = Float(9, Game, "SpeedMultiplier", 1.339214f, .01f, 5, "Launch speed multiplier",
                "Scale the base speed of external shots and camera pours. In Obi mode, this scales the game's launch speed.");
            EmissionVariation.Angle = Float(11, Game, "AngleDegrees", 30, 0, 180, "Maximum launch angle (degrees)",
                "Limit the random deviation from the launch direction for external shots and Obi particles. Set to 0 for no spread. Camera pours in strand mode follow the aim direction.");
            EmissionVariation.Speed = Float(11, Game, "SpeedPercent", 20, 0, 100, "Launch speed variation (%)",
                "Vary the speed of external shots and Obi particles after applying the multiplier. At 20, speeds range from 80% to 120%. Camera pours in strand mode skip random variation.");
            MoveFrom(Variation, EmissionVariation.Angle);
            MoveFrom(Variation, EmissionVariation.Speed);
            Plugin.GameLifetime = Float(9, Game, "LifetimeSeconds", 300, 0, 600, "Shot attachment lifetime (s)",
                "Age limit for shots and camera pours attached to a character. Airborne and floor droplets have separate lifetimes. Obi sets the lifetime at launch. Set to 0 for no time limit.");
            Plugin.GameMaxParticles = Bind(9, Game, "MaxParticlesPerOutlet", 800, "Shot particle limit per outlet",
                "Count airborne, attached and settled particles. External shots and camera pours have separate limits. Older particles are removed first.", new AcceptableValueRange<int>(1, 20000));
            Plugin.GameOffsetX = Float(9, Game, "LocalOffsetX", 0, -.2f, .2f, "Shot outlet X offset (AL units)",
                "Move the shot origin along the outlet's local X axis. An offset of 0.01 equals 1 mm.");
            Plugin.GameOffsetY = Float(9, Game, "LocalOffsetY", 0, -.2f, .2f, "Shot outlet Y offset (AL units)",
                "Move the shot origin along the outlet's local Y axis. An offset of 0.01 equals 1 mm.");
            Plugin.GameOffsetZ = Float(9, Game, "LocalOffsetZ", 0, -.2f, .2f, "Shot outlet Z offset (AL units)",
                "Move the shot origin along the outlet's local Z axis. An offset of 0.01 equals 1 mm.");

            Plugin.Leak = Bind(4, Residual, "Enabled", true, "Enable timed leaks",
                "Check for leaks at random intervals. In strand mode, spitting and withdrawal share the leak settings and work even when timed leaks are off.");
            Plugin.LeakMin = Float(4, Residual, "IntervalMinSeconds", 5, .1f, 3600, "Minimum leak check interval (s)",
                "Shortest wait between timed leak checks, measured in game time.");
            Plugin.LeakMax = Float(4, Residual, "IntervalMaxSeconds", 47.26026f, .1f, 3600, "Maximum leak check interval (s)",
                "Choose a random wait between the two intervals. Reversed bounds are swapped automatically.");
            Plugin.LeakChance = Float(4, Residual, "Chance", .6f, 0, 1, "Leak chance per check",
                "Set the base chance of a timed leak from 0 to 1. A value of 0.6 gives a 60% chance before AL Pregnancy scaling.");
            Plugin.ScaleByPregnancyResidual = Bind(4, Residual, "ScaleByPregnancyResidual", true, "Link timed leaks to AL Pregnancy",
                "Scale vaginal leak chance and amount by the residual fraction saved by AL Pregnancy. With the link off or unavailable, use events from the current time period. Anal leaks always use those events.");
            Plugin.NativeAmount = Float(4, Residual, "NativeFlowAmountMultiplier", 1, 0, 5, "Leak amount multiplier",
                "Scale each strand's flow rate for timed leaks, spitting and withdrawal. Set to 0 to stop new strands for these events. In Obi mode, this scales the particle count for timed leaks.");
            Plugin.NativeSpeed = Float(4, Residual, "NativeFlowSpeedMultiplier", 1, .01f, 5, "Leak speed multiplier",
                "Scale the base leak speed before applying random variation. In Obi mode, this scales the game's launch speed for timed leaks.");
            Plugin.DripLifetime = Float(4, Residual, "PhysicalLifetimeSeconds", 300, 0, 600, "Leak attachment lifetime (s)",
                "Age limit for leak strands attached to a character. Airborne and floor droplets have separate lifetimes. Obi sets the lifetime at launch. Set to 0 for no time limit.");
            Plugin.NativeMaxParticles = Bind(4, Residual, "NativeFlowMaxParticlesPerOutlet", 400, "Leak particle limit per outlet",
                "Count airborne, attached and settled particles. Original particles take priority over new contact and hanging strands.", new AcceptableValueRange<int>(1, 20000));
            Plugin.ShareLeakageLimit = Bind(4, Residual, "ShareLimitAcrossCharacters", true, "Share leak limits across characters",
                "Share particle and strand limits for each outlet type across all characters. Turn off to give each character separate limits.");
            Plugin.DripOffsetX = Float(4, Residual, "PhysicalLocalOffsetX", 0, -.2f, .2f, "Leak outlet X offset (AL units)",
                "Move the leak origin along the outlet's local X axis. An offset of 0.01 equals 1 mm.");
            Plugin.DripOffsetY = Float(4, Residual, "PhysicalLocalOffsetY", 0, -.2f, .2f, "Leak outlet Y offset (AL units)",
                "Move the leak origin along the outlet's local Y axis. An offset of 0.01 equals 1 mm.");
            Plugin.DripOffsetZ = Float(4, Residual, "PhysicalLocalOffsetZ", 0, -.2f, .2f, "Leak outlet Z offset (AL units)",
                "Move the leak origin along the outlet's local Z axis. An offset of 0.01 equals 1 mm.");

            SlimeMaterial.OriginalAppearance = Bind(10, Appearance, "UseOriginalGameAppearance", false, "Use original game appearance",
                "Use the original fluid material in Obi mode. For the legacy strand shader, also enable native refraction in group 12.");
            SlimeMaterial.Transparency = Float(10, Appearance, "TransparencyPercent", 17.90393f, 0, 100, "3D fluid transparency (%)",
                "Control overall 3D fluid visibility. Set to 100 to hide it. Use White transparency in group 12 to remove only the white tint. The legacy native shader limits intermediate values.");
            Plugin.GroundLifetime = Float(10, Appearance, "GroundLifetimeSeconds", 57.64192f, 0, 600, "Floor droplet lifetime (s)",
                "Count from when each droplet settles on the floor. Changes apply to existing droplets using their original settling times. Set to 0 for no time limit.");

            // Older materials and camera contacts still use these hidden values.
            SlimeMaterial.HighlightStrength = Hidden(10, Appearance, "SlimeHighlightStrength", 0f, new AcceptableValueRange<float>(0, 10));
            SlimeMaterial.Mirror = Hidden(10, Appearance, "SlimeMirrorReflection", true);
            SlimeMaterial.MirrorStrength = Hidden(10, Appearance, "SlimeMirrorReflectionStrengthPercent", 100f, new AcceptableValueRange<float>(0, 100));

            Plugin.KeepObiCollisions = Bind(10, Appearance, "KeepObiCollisionsEnabled", false, "Keep Obi collisions active",
                "Keep fluid colliders aligned with visible characters during H scenes, conversations and ALMMD. Turn off to let the game manage collisions.");
            TrailPhysics.ConfigureSettings(
                Float(10, Appearance, "SurfaceWidthPercent", 1, 1, 100, "Obi surface thickness (%)",
                    "Scale the thickness of Obi fluid on skin, clothing and hair. A value of 100 gives full thickness. Adjust strand width in group 12."),
                Bind(10, Appearance, "AnchorRangeRatio", 1.2f, "Obi attachment range multiplier",
                    "Multiply the Obi interaction radius to set how far a droplet can move before forming a new attachment."),
                Bind(10, Appearance, "GroundPushThreshold", .02f, "Obi floor settling threshold",
                    "Settle floor droplets when the push from nearby particles falls below this value. Higher values allow earlier settling. Set to 0 to disable settling."));

            Plugin.SkinPaintRadius = Float(8, Flow, "SkinPaintRadius", .01f, 0, 2, "Skin trail radius (AL units)",
                "Paint the face and body within this radius of a skin contact, including camera pours. A radius of 0.01 equals 1 mm. Set to 0 to stop new marks.");
            Plugin.BodyTrailWidth = Float(8, Flow, "BodyTrailWidthPercent", 18.34061f, 0, 200, "Clothing trail width (%)",
                "Scale the brush for new clothing marks. Use 100 for full width or 0 to stop new marks. Camera pours use the game's clothing marks.");
            Plugin.HairFlow = Bind(8, Flow, "Hair", true, "Enable hair trails",
                "Paint flowing trails where droplets or camera pours touch hair. Strand collisions with hair in group 11 also require this setting.");
            Plugin.HairPaintRadius = Float(8, Flow, "HairPaintRadius", .02f, 0, 2, "Hair trail radius (AL units)",
                "Paint hair within this radius of a hair contact, including camera pours. A radius of 0.01 equals 1 mm. Set to 0 to stop new marks.");
            Plugin.HairOpacity = Float(8, Flow, "HairOpacity", .1790393f, 0, 1, "Hair trail opacity",
                "Set the maximum opacity of hair trails from 0 to 1. A value of 0 hides trails while fluid continues to flow.");

            Plugin.Arousal = Bind(6, Arousal, "Enabled", true, "Enable clothing wetness from arousal",
                "Apply the wetness and transparency settings below to the front of the lower garment when arousal reaches the threshold in an H scene.");
            Plugin.Threshold = Float(6, Arousal, "GaugeThreshold", 70, 0, 100, "Arousal threshold (%)",
                "Start clothing updates when the character's arousal gauge reaches this level.");
            Plugin.ArousalInterval = Float(6, Arousal, "IntervalSeconds", 6, .1f, 300, "Clothing update interval (s)",
                "Wait this long between updates while arousal stays at or above the threshold.");
            Plugin.ClothWet = Float(5, Clothing, "WetMinimum", .35f, 0, 1, "Minimum clothing wetness",
                "Set the minimum wetness for clothing affected by leaks or arousal. Use 0 to leave wetness unchanged or 1 to fully wet the area.");
            Plugin.ClothTransparency = Float(5, Clothing, "TransparencyMinimum", .15f, 0, 1, "Minimum clothing transparency",
                "Set the minimum transparency for clothing affected by leaks or arousal. Use 0 to leave transparency unchanged or 1 for full transparency.");

            Plugin.Debug = Bind(7, Diagnostics, "EventLogging", false, "Log detailed events",
                "Log scene transitions, fluid creation, surface preservation and cleanup. The load message, warnings and errors remain visible when this is off.");

            RemoveObsolete(9, Game, "MaxConcurrentPerOutlet");
            RemoveObsolete(4, Residual, "NativeFlowMaxConcurrentPerOutlet");
            RemoveObsolete(4, Residual, "Amount");
            RemoveObsolete(4, Residual, "RadiusMeters");
            RemoveObsolete(6, Arousal, "Amount");
            RemoveObsolete(6, Arousal, "RadiusMeters");
            RemoveObsolete(10, "10 Strand simulation", "WithdrawalSpeed");
            // These entries belong to removed settings from earlier releases.
            RemoveLegacy(4, "IncludeGamePhysicalFlows", Plugin.IncludeGameFlows);
            RemoveLegacy(8, "Clothes");
            RemoveLegacy(4, "PhysicalParticleCount");
            RemoveLegacy(4, "PhysicalParticleInterval");
            RemoveLegacy(4, "PhysicalDownwardSpeed");
            StrandConfig.Configure(config);
            WaterGunStream.Configure(config);
            // Migrate the former strand default only on the first load with
            // regrowth. A later manual choice of 81 must survive a restart.
            if (StrandConfig.UseStrands.Value && !WasSaved(StrandConfig.SplitFraction.Definition)
                && Plugin.NativeMaxParticles.Value == 81)
                Plugin.NativeMaxParticles.Value = (int)Plugin.NativeMaxParticles.DefaultValue;
            config.Save();
        }
        finally { config.SaveOnConfigSet = autoSave; }
    }

    internal static bool WasSaved(ConfigDefinition definition) => existing.Contains(definition);

    // Binding consumes an orphaned key so it cannot reappear in the next save.
    // Prefer a previously saved destination, even when it equals the default.
    internal static void MoveFrom<T>(string oldSection, ConfigEntry<T> entry, T? previousDefault = null) where T : struct
    {
        var old = new ConfigDefinition(oldSection, entry.Definition.Key);
        if (!existing.Contains(old)) return;
        T value = config.Bind(old, previousDefault ?? (T)entry.DefaultValue).Value;
        if (!WasSaved(entry.Definition) && (!previousDefault.HasValue || !value.Equals(previousDefault.Value)))
            entry.Value = value;
        config.Remove(old);
    }

    private static void RemoveObsolete(int oldGroup, string group, string key)
    {
        var definition = new ConfigDefinition(group, key);
        if (existing.Contains(definition)) { config.Bind(definition, ""); config.Remove(definition); }
        RemoveLegacy(oldGroup, key);
    }

    private static void ReadSections()
    {
        if (!File.Exists(config.ConfigFilePath)) return;
        string section = "";
        foreach (string raw in File.ReadLines(config.ConfigFilePath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1];
                if (!Groups.Contains(section) && section.Length > 2 && section[2] == ' ' && int.TryParse(section[..2], out int id))
                    legacySections[id] = section;
            }
            else if (section.Length > 0 && line.IndexOf('=') is int equals && equals >= 0)
                existing.Add(new ConfigDefinition(section, line[..equals].Trim()));
        }
    }

    private static ConfigEntry<float> Float(int oldGroup, string group, string key, float value, float min, float max, string label, string description) =>
        Bind(oldGroup, group, key, value, label, description, new AcceptableValueRange<float>(min, max));

    private static ConfigEntry<T> Hidden<T>(int oldGroup, string group, string key, T value, AcceptableValueBase range = null)
    {
        var entry = Bind(oldGroup, group, key, value, key,
            "Compatibility value retained from earlier versions. This retired control is hidden from the settings menu.", range);
        foreach (var tag in entry.Description.Tags)
            if (tag is ConfigurationManagerAttributes attributes) attributes.Browsable = false;
        return entry;
    }

    private static ConfigEntry<T> Bind<T>(int oldGroup, string group, string key, T value, string label, string description, AcceptableValueBase range = null)
    {
        var entry = config.Bind(group, key, value, NumericInput.Describe(key, label, order--, description, range));
        if (legacySections.TryGetValue(oldGroup, out string oldSection))
        {
            var old = new ConfigDefinition(oldSection, key);
            if (existing.Contains(old))
            {
                string serialized = config.Bind(old, "").Value;
                if (!existing.Contains(entry.Definition)) entry.SetSerializedValue(serialized);
                config.Remove(old);
            }
        }
        return entry;
    }

    private static void RemoveLegacy(int group, string key, ConfigEntry<bool> replacement = null)
    {
        if (!legacySections.TryGetValue(group, out string section)) return;
        var old = new ConfigDefinition(section, key);
        if (!existing.Contains(old)) return;
        string value = config.Bind(old, "").Value;
        if (replacement != null && !existing.Contains(replacement.Definition) &&
            !(legacySections.TryGetValue(9, out string game) && existing.Contains(new ConfigDefinition(game, "Enabled"))))
            replacement.SetSerializedValue(value);
        config.Remove(old);
    }
}
