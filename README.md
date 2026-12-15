# AL Fluid Dynamics

A BepInEx 6 IL2CPP plugin for **AmanatsuLocation**. Previously released as AL Fluid Continuity.

Fluid can stick to moving characters, run down a surface, stretch between two contact points and leave droplets behind. The plugin also handles camera pours, residual flows, wet trails and floor deposits.

## Install or upgrade

1. Install BepInEx 6 IL2CPP for AmanatsuLocation. Run the game once, then close it.
2. If you have AL Fluid Continuity, move its old `AL_FluidContinuity.dll` out of `BepInEx/plugins`. Keep your configuration file.
3. Download **AL_FluidDynamics-0.1.64.zip** from [Releases](https://github.com/rock-1995/AL_FluidDynamics/releases). Extract it into the game folder. Check for `BepInEx/plugins/AL_FluidDynamics/AL_FluidDynamics.dll`.
4. Start the game. With Configuration Manager installed, press **F1** and open **AL Fluid Dynamics**.

The plugin keeps the original BepInEx ID and reads `BepInEx/config/local.al.fluidcontinuity.cfg`. Existing settings take precedence. New installations and individual resets use the updated defaults.

### Particle lifetimes

Shots, camera pours and residual flows now default to **300 seconds (5 minutes)** for both attached and airborne fluid. Floor droplets keep their separate timer in group 06.

Upgrading preserves your settings. To use the five-minute limits with an existing configuration, reset the attachment and airborne lifetimes in both **03 Game emission** and **04 Residual leakage**. A value of 0 keeps that timer unlimited.

### Optional integrations

- The F1 window uses the IL2CPP build of [BepInEx Configuration Manager](https://github.com/BepInEx/BepInEx.ConfigurationManager/releases) and the AL IMGUI patcher from [AL BepisPlugins](https://github.com/IllusionMods/BepisPlugins/releases/tag/r21.1.4.1). Place `AL_IMGUIModule.Il2Cpp.CoreCLR.Patcher.dll` in `BepInEx/patchers/`.
- [AL Pregnancy](https://github.com/rock-1995/AL_Pregnancy.dll/releases/latest) can scale timed leakage using the character's residual fluid.

## Surface contacts

With strand mode enabled, the visible meshes of equipped accessories can catch droplets and support strands. These contacts do not leave a mark on the skin beneath the item. When the game rebuilds a character after an H scene, strands follow the matching hair, garment or accessory if its mesh layout is compatible.

**Keep Obi collisions active** in group 06 is off by default. Existing configurations retain their saved value.

## Adjust trail spacing

In **11 Strand contact**, **Trail bead spacing multiplier** defaults to **0.5** for a denser 3D trail. Set it to 1 to restore the previous spacing. As the pool moves, it leaves droplets closer together at lower values, which uses the available liquid over a shorter distance. **Volume to start pooling** must be above zero.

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

The project also accepts the `AL_GAME_ROOT` environment variable. If your interop folder differs from `BepInEx/interop-AmanatsuLocation/interop`, pass `-p:InteropDir="path-to-interop"`. The DLL is generated in `source/bin/Release/net6.0/`. The current build reads its materials from the game at runtime and does not require the legacy shader tools.
