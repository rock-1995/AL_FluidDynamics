using System;
using BepInEx.Configuration;
using N3 = System.Numerics.Vector3;

namespace AL_FluidDynamics;

internal static class StrandConfig
{
    private const string Simulation = "10 Strand simulation";
    private const string Contact = "11 Strand contact";
    internal static ConfigEntry<bool> UseStrands, PaintOnContact, HitGround, HitHair;
    internal static ConfigEntry<int> BurstCount, MaxGameStrandsPerOutlet, MaxLeakStrandsPerOutlet;
    internal static ConfigEntry<float> BurstWindow;
    internal static ConfigEntry<float> GameSpeed, LeakSpeed, ContactRadius;
    internal static ConfigEntry<float> SlideSpeed, SlideLimit, PullSlide, AirLifetime, FadeDuration;
    internal static ConfigEntry<bool> LeakDownward;
    internal static ConfigEntry<int> FlowCount;
    internal static ConfigEntry<float> FlowInterval;
    internal static ConfigEntry<float> LeakAngle, LeakVariation, LeakAirLifetime, LeakFadeDuration;
    internal static ConfigEntry<float> LeakWhiteTransparency;
    internal static ConfigEntry<float> LeakContactRadius, LeakSlideSpeed, LeakSlideLimit, LeakPullSlide;
    internal static ConfigEntry<float> Inertia, MotionSmoothing, SwingDamping;
    internal static ConfigEntry<float> ShedAcceleration, BridgeDistance, BridgeSeparation, SplitFraction, StrandLength;
    internal static ConfigEntry<float> PoolVolume, PoolBeadSpacing, IdleDropLifetime;

    private static readonly Dictionary<ConfigEntryBase, ConfigEntryBase> leakOptions = new();
    private static ConfigEntry<float> flowMin, flowMax, durationMin, durationMax, interval, residue;
    private static ConfigEntry<float> gravity, density, compliance, viscosity, drag, redistribution, radius;
    private static ConfigEntry<float> stretchMin, stretchMax, quickChance, quickDelay, delayMin, delayMax;
    private static ConfigEntry<float> release, reattach;
    private static ConfigEntry<int> pointsMin, pointsMax, frequency, iterations, substeps;

    internal static void Configure(ConfigFile config)
    {
        int order = 800;
        string group = Simulation, previous = null;
        ConfigEntry<T> Bind<T>(string key, T value, string label, string description, AcceptableValueBase range = null) where T : struct
        {
            var entry = config.Bind(group, key, value, NumericInput.Describe(key, label, order--, description, range));
            if (previous != null) Settings.MoveFrom(previous, entry);
            return entry;
        }
        ConfigEntry<float> Float(string key, float value, float min, float max, string label, string description) =>
            Bind(key, value, label, description, new AcceptableValueRange<float>(min, max));
        ConfigEntry<int> Int(string key, int value, int min, int max, string label, string description) =>
            Bind(key, value, label, description, new AcceptableValueRange<int>(min, max));

        UseStrands = Bind("Enabled", true, "Enable strand mode",
            "Use strands for shots and camera pours in group 03 and leaks in group 04. Turn off to use Obi mode. Switching clears 3D fluid but keeps surface marks.");
        frequency = Int("SimulationHz", 60, 10, 240, "Simulation frequency (Hz)",
            "Number of simulation steps per second. Higher values increase CPU use.");
        iterations = Int("ConstraintIterations", 2, 1, 32, "Constraint iterations per step",
            "How many times the solver corrects segment lengths in each step.");
        substeps = Int("MaxSimulationSubsteps", 4, 1, 32, "Maximum steps per frame",
            "Limit how many simulation steps can run in one frame when the frame rate drops.");

        Inertia = Float("Inertia", 1.3100437f, 0, 2, "Inertia multiplier",
            "How strongly attached fluid responds to motion. Use 1 for full inertia or 0 to disable inertia and motion shedding.");
        MotionSmoothing = Float("MotionSmoothing", .008733623f, 0, .5f, "Motion smoothing (s)",
            "Smooth changes in attachment velocity to reduce animation jitter. Set to 0 for no smoothing.");
        SwingDamping = Float("SwingDamping", 0, 0, 30, "Swing damping (1/s)",
            "Higher values stop swinging sooner. At 0, only drag and viscosity slow the swing.");

        group = Contact;
        PaintOnContact = Bind("PaintOnContact", true, "Paint on contact",
            "Leave wet marks on contact and along skin slides using the trail settings in group 07. Sliding only fills dry pixels.");
        HitGround = Bind("HitGround", true, "Collide with the ground",
            "Check for ground contact along each droplet's path.");
        HitHair = Bind("HitHair", true, "Collide with hair",
            "Check for hair contact along each droplet's path. Requires hair trails in group 07.");

        BridgeDistance = Float("BridgeDistance", .006550218f, 0, .05f, "Contact detection distance (m)",
            "Start tracking contact when an opposing surface comes within this distance of a droplet. Set to 0 to disable contact strands.");
        BridgeSeparation = Float("BridgeSeparation", .002f, 0, .05f, "Separation to form a strand (m)",
            "Form a strand when the gap between the surfaces increases by this much from its smallest value since contact. At 0, any separation counts. Droplet sliding alone never triggers a strand.");
        ShedAcceleration = Float("ShedAcceleration", 1.5f, 0, 80, "Shedding acceleration (m/s²)",
            "A droplet sheds a hanging strand when motion pulls it along or away from the surface at this acceleration. Set to 0 to disable motion shedding.");
        SplitFraction = Float("SplitFraction", .5f, 0, .95f, "Volume fraction for new strands",
            "Share of the droplet transferred to a contact or hanging strand. Both share the original lifetime and particle limit. Set to 0 to disable both effects.");
        StrandLength = Float("RegrownLength", .08f, .005f, .2f, "New strand rest length (m)",
            "Rest length before stretching. The viscosity of the source limits the total length. Stretch and delay can break the strand sooner.");
        PoolVolume = Float("PoolVolume", .17467248f, 0, 10, "Volume to start pooling (mL)",
            "Add the volumes of all connected deposits across sources, surfaces and characters. A pool keeps flowing while connected. A single drop can qualify on its own. Set to 0 to disable pooling.");
        PoolBeadSpacing = Float("PoolBeadSpacing", .18340611f, 0, 1, "Trail bead spacing multiplier",
            "Spacing between deposits at the trailing edge, relative to the sum of two radii. At 0 any separation counts. Smaller values leave denser trails. Spacing does not change pooling distance.");

        IdleDropLifetime = Float("IdleDropLifetime", 10, 0, 600, "Stationary single droplet lifetime (s)",
            "Remove a stationary, unlinked droplet on a character after this many seconds alone. Sliding, touching another droplet or joining a strand resets the timer. Set to 0 to disable this timer.");

        group = Settings.Game;
        previous = Simulation;
        BurstCount = Int("BurstCount", 8, 0, 32, "External shots per animation",
            "Set a fixed number of shots, each with its own volume. Use 0 to follow animation events. Camera pours always fire once per press.");
        BurstWindow = Float("BurstWindow", 5.4032755f, .05f, 15, "Shot window (s)",
            "For a fixed count, the first shot fires immediately. The interval is the window divided by the count. Remaining shots stop when the animation ends.");
        MaxGameStrandsPerOutlet = Int("MaxGameStrandsPerOutlet", 0, 0, 2000, "Maximum shots per outlet",
            "Count external shots and camera pours separately. Remove the oldest shot and all its fragments when over the limit. Set to 0 for the particle limit only.");
        GameSpeed = Float("GameSpeed", 1.048035f, 0, 20, "Base launch speed (m/s)",
            "Launch speed for external shots and camera pours before the speed multiplier.");

        flowMin = Float("FlowRateMin", 3, 0, 100, "Minimum flow rate (mL/s)",
            "Each strand uses a random rate between the two limits before the amount multiplier. Set equal limits for a fixed rate.");
        flowMax = Float("FlowRateMax", 4, 0, 100, "Maximum flow rate (mL/s)",
            "At the same speed, higher flow rates produce thicker strands.");
        durationMin = Float("EmissionDurationMin", .15f, .01f, 60, "Minimum emission duration (s)",
            "Each strand emits for a random duration between the two limits.");
        durationMax = Float("EmissionDurationMax", .3f, .01f, 60, "Maximum emission duration (s)",
            "Longer emissions usually release more fluid.");
        interval = Float("EmissionInterval", .025f, .01f, 1, "Particle emission interval (s)",
            "Time between new particles. Shorter intervals produce more particles along the strand.");
        pointsMin = Int("MaxPointsMin", 8, 4, 256, "Minimum particle limit per strand",
            "Each strand gets a random particle limit between the two bounds, including the root particle.");
        pointsMax = Int("MaxPointsMax", 32, 4, 256, "Maximum particle limit per strand",
            "Emission stops early if the unbroken strand reaches its particle limit.");
        residue = Float("ResidueFraction", .08f, 0, .5f, "Volume fraction at the outlet",
            "Fraction of the flow that stays at the outlet. A value of 0.08 keeps 8%. Camera pours leave no residue.");
        release = Float("RootReleaseDelay", 5, 0, 60, "Root release delay (s)",
            "Time the root follows the outlet after emission stops. Set to 0 to disable timed release.");

        gravity = Float("Gravity", 4.9f, 0, 50, "Gravity (m/s²)",
            "Higher values pull strands down faster.");
        density = Float("Density", 1, .01f, 10, "Density (g/mL)",
            "Mass per unit of fluid. Heavier droplets resist changes in position under tension.");
        compliance = Float("Compliance", .01f, .000001f, 1, "Stretch compliance (s²/g)",
            "Lower values make strands harder to stretch.");
        viscosity = Float("Viscosity", 14, 0, 100, "Viscous damping (1/s)",
            "Damp relative motion and allow 2 cm of continuous strand per unit. At 7 the limit is 14 cm. At 14 it is 28 cm. Zero leaves separate drops. Stretch can break the strand sooner.");
        drag = Float("AirDrag", .6f, 0, 100, "Air drag (1/s)",
            "Higher values slow airborne droplets more quickly.");
        redistribution = Float("VolumeRedistributionRate", .8f, 0, 100, "Volume redistribution rate (1/s)",
            "Gradually even out the thickness of neighboring segments. Set to 0 to stop redistribution.");
        radius = Float("MaxRadius", .03f, .00001f, .2f, "Maximum droplet radius (m)",
            "Limit the physical radius of droplets as neighboring particles move closer together.");

        stretchMin = Float("BreakStretchRatioMin", 1.5f, 1.1f, 20, "Minimum stretch ratio for breaking",
            "Each strand gets a random threshold. At 1.5, the break timer starts when a segment exceeds 1.5 times its rest length.");
        stretchMax = Float("BreakStretchRatioMax", 2, 1.1f, 20, "Maximum stretch ratio for breaking",
            "Higher values allow more stretch. The break timer resets when the segment returns within the threshold.");
        quickChance = Float("QuickBreakChance", .5f, 0, 1, "Quick break probability",
            "Chance that a strand uses the quick delay. Use 0 for the normal delay only or 1 for the quick delay only.");
        quickDelay = Float("QuickBreakDelay", .05f, 0, 60, "Quick break delay (s)",
            "Time a segment must stay above the stretch threshold to break in quick mode.");
        delayMin = Float("BreakDelayMin", .1f, 0, 60, "Minimum normal break delay (s)",
            "Each strand in normal mode uses a random delay between the two limits.");
        delayMax = Float("BreakDelayMax", 2, 0, 60, "Maximum normal break delay (s)",
            "Longer delays let stretched segments stay connected longer.");
        AirLifetime = Float("AirLifetime", 300, 0, 600, "Airborne lifetime (s)",
            "Applies to unsupported strands. Attached strands use the attachment lifetime and ground fluid uses group 06. Set to 0 for no timed expiry. Particle limits and cleanup still apply.");
        FadeDuration = Float("FadeDuration", 0, 0, 60, "Fade duration (s)",
            "Time spent fading before timed expiry. Set to 0 to disable fading.");

        previous = Contact;
        ContactRadius = Float("ContactRadius", .005f, 0, .1f, "Collision radius (m)",
            "Check for surfaces within this radius along each droplet's path. Larger values detect more contacts.");
        reattach = Float("ReattachDelay", .1f, 0, 5, "Reattachment delay (s)",
            "Wait this long after detaching before attaching again. New droplets ignore only the emitter for at least 0.05 s.");
        SlideSpeed = Float("SlideSpeed", StrandPool.ShotSpeed, 0, 1, "Surface slide speed (m/s)",
            "Downhill speed for attached drops. At zero, independent drops stop and flowing pools use the default speed.");
        SlideLimit = Float("SlideLimit", .01f, 0, 1, "Surface slide distance limit (m)",
            "Total distance an independent drop can slide. At 0 it stays in place. A flowing pool ignores this limit, including zero.");
        PullSlide = Float("PullSlide", 1.0480349f, 0, 20, "Slide rate under tension (1/s)",
            "How strongly neighboring particles pull an attached droplet along the surface. Set to 0 to disable sliding under tension.");

        group = Settings.Residual;
        previous = null;

        // A saved leak value always wins. On upgrades, inherit a formerly shared
        // value once, even if its key still lives in group 10 or 11. Fresh installs
        // and resets use the leak default. Independent options never inherit.
        ConfigEntry<T> Copy<T>(ConfigEntry<T> source, T? tuned = null, string label = null, string text = null,
            string sharedSection = Simulation) where T : struct
        {
            var description = source.Description;
            var attributes = description.Tags.OfType<ConfigurationManagerAttributes>().First();
            var entry = Bind(source.Definition.Key, tuned ?? (T)source.DefaultValue,
                label ?? attributes.DispName, text ?? description.Description, description.AcceptableValues);
            if (sharedSection != null && !Settings.WasSaved(entry.Definition) &&
                (!tuned.HasValue || Settings.WasSaved(source.Definition) ||
                 Settings.WasSaved(new ConfigDefinition(sharedSection, source.Definition.Key))))
                entry.Value = source.Value;
            return entry;
        }

        FlowCount = Int("FlowCount", 5, 1, 32, "Strands per leak event",
            "Applies to spitting, timed leaks and withdrawal. Each strand has its own volume, speed and direction.");
        FlowInterval = Float("FlowInterval", .3f, 0, 15, "Interval between strands (s)",
            "Time between strands from one event. Use 0 to emit all at once. Timed leak checks have a separate interval.");
        MaxLeakStrandsPerOutlet = Int("MaxLeakStrandsPerOutlet", 0, 0, 2000, "Maximum strands per outlet",
            "Remove the oldest strand when over the limit. The setting for sharing limits across characters applies. Set to 0 for the particle limit only.");
        LeakDownward = Bind("LeakDownward", true, "Direct leaks downward",
            "Leaks start downward. For spitting, fluid exits through the mouth opening at a speed adjusted to reach cupped hands. Turn off to use the outlet direction. Angle variation applies in both modes.");
        LeakSpeed = Float("LeakSpeed", .06f, 0, 20, "Base leak speed (m/s)",
            "Initial speed for spitting, timed leaks and withdrawal before the speed multiplier.");
        Settings.MoveFrom(Simulation, LeakSpeed, .25f);
        Settings.MoveFrom(Simulation, MaxLeakStrandsPerOutlet);
        LeakWhiteTransparency = Float("WhiteTransparencyPercent", 50, 0, 100, "Leak white transparency (%)",
            "Set white transparency for timed leaks, spitting and withdrawal independently of group 12. Set to 100 for clear fluid.");
        LeakAngle = Copy(EmissionVariation.Angle, label: "Maximum leak angle (degrees)",
            text: "Maximum random deviation from the launch direction. Set to 0 for no deviation.");
        LeakVariation = Copy(EmissionVariation.Speed, label: "Leak speed variation (%)",
            text: "Random variation after the speed multiplier. A value of 20 gives 80% to 120% of the adjusted speed. Set to 0 for no variation.");

        leakOptions.Clear();
        leakOptions.Add(flowMin, Copy(flowMin, 0f, sharedSection: null));
        leakOptions.Add(flowMax, Copy(flowMax));
        leakOptions.Add(durationMin, Copy(durationMin, .3f));
        leakOptions.Add(durationMax, Copy(durationMax, .4f));
        leakOptions.Add(interval, Copy(interval));
        leakOptions.Add(pointsMin, Copy(pointsMin, 20));
        leakOptions.Add(pointsMax, Copy(pointsMax));
        leakOptions.Add(residue, Copy(residue, text: "Fraction of the flow that stays at the outlet. A value of 0.08 keeps 8%."));
        leakOptions.Add(release, Copy(release, 3f, sharedSection: null));

        leakOptions.Add(gravity, Copy(gravity, 2f));
        leakOptions.Add(density, Copy(density));
        leakOptions.Add(compliance, Copy(compliance, .002f));
        var leakViscosity = Copy(viscosity, 7f, sharedSection: null);
        // The new leak tint is saved on the first upgrade. An explicit choice
        // of 24 after that must survive subsequent launches.
        if (!Settings.WasSaved(LeakWhiteTransparency.Definition) &&
            (!Settings.WasSaved(leakViscosity.Definition) || leakViscosity.Value == 24f))
            leakViscosity.Value = viscosity.Value * .5f;
        leakOptions.Add(viscosity, leakViscosity);
        leakOptions.Add(drag, Copy(drag));
        leakOptions.Add(redistribution, Copy(redistribution));
        leakOptions.Add(radius, Copy(radius));

        leakOptions.Add(stretchMin, Copy(stretchMin, 4f));
        leakOptions.Add(stretchMax, Copy(stretchMax, 6f));
        leakOptions.Add(quickChance, Copy(quickChance, 0f));
        leakOptions.Add(quickDelay, Copy(quickDelay));
        leakOptions.Add(delayMin, Copy(delayMin, .8f));
        leakOptions.Add(delayMax, Copy(delayMax));
        LeakAirLifetime = Copy(AirLifetime);
        LeakFadeDuration = Copy(FadeDuration);

        LeakContactRadius = Copy(ContactRadius);
        leakOptions.Add(reattach, Copy(reattach, .14f, sharedSection: null));
        LeakSlideSpeed = Copy(SlideSpeed, StrandPool.LeakSpeed, sharedSection: null);
        LeakSlideLimit = Copy(SlideLimit, .14847162f, sharedSection: null);
        LeakPullSlide = Copy(PullSlide, .5f, sharedSection: Contact);
    }

    internal static StrandSettings Create(float amount, bool leak = false)
    {
        T Value<T>(ConfigEntry<T> source) => (leak ? (ConfigEntry<T>)leakOptions[source] : source).Value;
        float Sample(ConfigEntry<float> a, ConfigEntry<float> b)
        {
            float start = Value(a);
            return start + Random.Shared.NextSingle() * (Value(b) - start);
        }
        int min = Value(pointsMin), max = Value(pointsMax);
        return new()
        {
            FlowRate = amount * Sample(flowMin, flowMax),
            EmissionDuration = Sample(durationMin, durationMax),
            EmissionInterval = Value(interval),
            MaxPoints = (int)Random.Shared.NextInt64(Math.Min(min, max), (long)Math.Max(min, max) + 1),
            ResidueFraction = Value(residue),
            RootReleaseDelay = Value(release),
            Gravity = new N3(0, -Value(gravity), 0),
            Inertia = Inertia.Value,
            MotionSmoothing = MotionSmoothing.Value,
            SwingDamping = SwingDamping.Value,
            Density = Value(density),
            Compliance = Value(compliance),
            Viscosity = Value(viscosity),
            AirDrag = Value(drag),
            VolumeRedistributionRate = Value(redistribution),
            MaxRadius = Value(radius),
            BreakStretchRatio = Sample(stretchMin, stretchMax),
            BreakDelay = Random.Shared.NextSingle() < Value(quickChance) ? Value(quickDelay) : Sample(delayMin, delayMax),
            FixedSimulationDelta = 1f / frequency.Value,
            ConstraintIterations = iterations.Value,
            MaxSimulationSubsteps = substeps.Value,
            ReattachDelay = Value(reattach)
        };
    }
}
