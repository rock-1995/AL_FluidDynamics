# AL Fluid Dynamics

A BepInEx 6 IL2CPP plugin for **AmanatsuLocation**. Previously released as AL Fluid Continuity.

Fluid can stick to moving characters, run down a surface, stretch between two contact points and leave droplets behind. The plugin also handles camera pours, residual flows, wet trails and floor deposits.

## Install or upgrade

1. Install BepInEx 6 IL2CPP for AmanatsuLocation. Run the game once, then close it.
2. If you have AL Fluid Continuity, move its old `AL_FluidContinuity.dll` out of `BepInEx/plugins`. Keep your configuration file.
3. Download **AL_FluidDynamics-0.1.80.zip** from [Releases](https://github.com/rock-1995/AL_FluidDynamics/releases) and extract it into the game folder. Check for `BepInEx/plugins/AL_FluidDynamics/AL_FluidDynamics.dll`.
4. Start the game. With Configuration Manager installed, press **F1** and open **AL Fluid Dynamics**.

The plugin keeps the original BepInEx ID and reads `BepInEx/config/local.al.fluidcontinuity.cfg`. Existing settings take precedence. New installations and individual resets use the updated defaults.

### Optional integrations

- The F1 window uses the IL2CPP build of [BepInEx Configuration Manager](https://github.com/BepInEx/BepInEx.ConfigurationManager/releases) and the AL IMGUI patcher from [AL BepisPlugins](https://github.com/IllusionMods/BepisPlugins/releases/tag/r21.1.4.1). Place `AL_IMGUIModule.Il2Cpp.CoreCLR.Patcher.dll` in `BepInEx/patchers/`.
- [AL Pregnancy](https://github.com/rock-1995/AL_Pregnancy.dll/releases/latest) can scale timed leakage using the character's residual fluid.
- With [AL Expressions](https://github.com/rock-1995/AL_Expressions) 0.1.12, enable **10 Strand simulation** for shared particle tears and saliva. The expression settings choose the sources and timing. Each drop follows the face mesh and can join nearby deposits. The water gun can wash both particle and texture trails.

## Enter a value

The slider shows a suggested range. To go further, type in the field beside it. For example, enter **0.3** for refraction. Values such as opacity, probabilities and particle counts retain their physical or numerical limits. High emission rates, mesh detail and iteration counts can increase CPU time and memory use.

## Adjust the white tint

With **10 Strand simulation** enabled, leave **Use native refraction** off in **12 Strand appearance**. Set **White transparency (%)** to **0** for the strongest white or **100** for clear strands with highlights and refraction. Thick drops scatter more light than thin threads. Group 12 defaults to **0** for direct shots. **04 Residual leakage** has its own setting, initially **50**. The settings affect 3D liquid only. Surface marks are controlled separately.

**Highlight strength** adjusts the reflections. Try **0.01** for a small bend or **0.1** for stronger refraction. At zero, the shader skips the background sample. **3D fluid transparency (%)** in group 06 hides ordinary 3D fluid at 100.

## Limit strand length

Set **Viscous damping (1/s)** in **03 Game emission** or **04 Residual leakage**. Each unit allows **2 cm** of connected strand, measured along the path through the droplets. The defaults allow **28 cm** for shots and camera pours and **14 cm** for leaks. Set it to 0 for separate droplets. The stretch settings can break a strand sooner. A break keeps the liquid on both sides.

## Water gun

Open **13 Water gun** in F1. Hold the trigger for continuous fire in either mode. Turn off **Use clear water particles** to restore the original spray.

Opening the water gun keeps the character's existing droplets and marks. The clear jet and its runoff pick up drops they touch. Those drops use the gun's surface speed and expire within its **Surface lifetime (s)**. Repeated hits do not restart the timer. The original spray rinses at impact points.

**Paint water on skin and clothing** (`PaintSkin`) is off by default. Water still washes older marks as it dries. Turn it on to see the water cover earlier marks on the face, body and clothing. Untouched marks, wetness and hit reactions keep their usual behavior. The game controls texture drying separately from the 3D drop lifetime.

The fixed stain switch in group 01 also stays in effect during the water gun scene. Clothing wetness and transparency are separate from fixed stains and painted water.

- **Launch speed (%)** changes the trajectory. **Particle rate (%)** changes how many particles can hit per second, which also affects wetness and reactions.
- **Surface flow speed (m/s)** defaults to **0.18** on a vertical surface. Shallow slopes slow the water down. **Surface lifetime (s)** defaults to **1.5**. Set it to **0** to remove drops on impact.
- **Particle radius (mm)** affects contact size. **Water width variation**, **Water highlight strength** and **Water refraction strength** affect appearance only. Lower **Water mesh sides** or **Water particle limit** to reduce rendering work.

The clear spray checks the same visible face, body, clothing, accessories, hair and ground as ordinary strands. For hair, enable **Enable hair trails** in group 07 and **Collide with hair** in group 11.

## Surface contacts

A fresh leak can hit clothing immediately. Overlapping residual streams share optical depth, so several layers at the outlet retain the selected white transparency.

For timed leaks and withdrawal, touching drops share a branch while pooling is enabled. A loose end hanging from a surface breaks away after the stream's break delay. A strand held at both ends still follows its length and stretch limits. On a near-horizontal underside, the moving liquid drips off and leaves the trail bead behind.

With strand mode enabled, the visible meshes of equipped accessories can catch droplets and support strands. These contacts do not leave a mark on the skin beneath the item. When the game rebuilds a character after an H scene, strands follow the matching hair, garment or accessory if its mesh layout is compatible.

**Keep Obi collisions active** in group 06 is off by default. Existing configurations retain their saved value.

With **Paint on contact** enabled, sliding droplets leave trails on dry skin. Wet pixels keep their existing thickness until the liquid washes away or evaporates.

In **11 Strand contact**, **Stationary single droplet lifetime (s)** defaults to **10**. Sliding, touching another droplet or joining a strand resets the timer. Set it to 0 to disable this timer.

The default particle limits are **800** per shot outlet and **400** per residual outlet. Tears and saliva share a separate budget of **512** particles per character. The water gun keeps its own **1,500** particle limit. The attachment and airborne lifetimes in groups 03 and 04 remain at **300 seconds** by default. The surface evaporation multiplier stays at **0**.

## Adjust trail spacing

Neighboring droplets left by the same moving pool keep a thin film as the surface stretches. The film narrows and breaks when stretched too far. Rinsing a droplet releases its film. The extra reach applies only to the visible trail and leaves pooling distance and fluid volume unchanged.

In **11 Strand contact**, **Volume to start pooling** sets the total needed to start a flow. The default is about **0.175 mL**. Set it to 0 to disable pooling. A single large drop can qualify. Nearby deposits also count together across streams, emission times, characters and opposite sides of clothing. The gap between their surfaces can be up to the smaller radius. Each drop keeps its own attachment.

The leading drop keeps moving. The pool leaves smaller droplets at the trailing edge. **Trail bead spacing multiplier** controls only the spacing of those deposits. It defaults to about **0.1834**. Lower values leave a denser trail. Flowing drops ignore the ordinary slide distance limit, even at zero. Once separated, a drop below the volume threshold returns to its ordinary limits.

## Tune contact strands

Open **11 Strand contact**. Distances are in metres.

| Setting | Default | Effect |
| --- | ---: | --- |
| Contact detection distance | 0.006550218 m | Start tracking a nearby opposing surface. Set to 0 to disable contact strands. |
| Separation to form a strand | 0.002 m | Start a strand when the gap grows by this amount from its smallest value since contact. At 0, any opening counts. |

For example, two surfaces touch at a gap of 6 mm, move closer to 3 mm and open to 5 mm. The 2 mm opening forms a strand even though both surfaces are still within the detection range. Sliding a droplet across a stationary surface does not count as opening the gap.

If contact is missed, try increasing the detection distance. If small movements create too many strands, increase the separation. Stretch and break settings in groups 03 and 04 control when an existing strand breaks.

See the [settings guide](source/README.txt) for flow, pooling, performance and troubleshooting. The [example configuration](source/presets/local.al.fluidcontinuity.cfg) contains the factory defaults.

## Build from source

Use a .NET SDK with the .NET 6 targeting pack. Start the game with BepInEx at least once to generate the interop assemblies. From the repository root, run the following command with your game directory.

```powershell
dotnet build source/AL_FluidDynamics.csproj -c Release -p:GameRoot="C:\Games\AmanatsuLocation"
```

The project also accepts the `AL_GAME_ROOT` environment variable. If your interop folder differs from `BepInEx/interop-AmanatsuLocation/interop`, pass `-p:InteropDir="path-to-interop"`. The DLL is generated in `source/bin/Release/net6.0/` and includes the prebuilt D3D11 strand and water wash shaders.

After editing HLSL, rebuild the affected bundle before building the DLL. On Windows with Python, UnityPy 1.25.4 and d3dcompiler_47, run `python source/Shaders/build_strand.py "C:\Games\AmanatsuLocation"` for strands or `python source/Shaders/build_wash.py "C:\Games\AmanatsuLocation"` for the water overlay.
