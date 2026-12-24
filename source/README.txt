AL Fluid Dynamics 0.1.80
AmanatsuLocation • BepInEx 6 IL2CPP

Installation

Close the game. If upgrading from AL Fluid Continuity, move AL_FluidContinuity.dll
out of BepInEx/plugins. Keep the existing configuration. Extract the install ZIP
into the game directory. Check that the only active copy is

    BepInEx/plugins/AL_FluidDynamics/AL_FluidDynamics.dll

Restart the game. Press F1 with the IL2CPP Configuration Manager and the AL
IMGUI patcher installed, or edit the following file while the game is closed.

    BepInEx/config/local.al.fluidcontinuity.cfg

The plugin keeps its original ID so existing settings and integrations work
after the rename. Resetting an entry restores the 0.1.80 default for that entry.

Type a number beside a slider to go beyond the suggested range. Opacity,
probability and similar fractions keep their natural limits. High particle
counts, mesh detail and simulation rates can increase CPU and memory use.

Settings by group

01  General
    Enable the plugin and control the game's static stains independently.

02  Persistence and evaporation
    Keep surface effects and moving droplets between scenes. Evaporation affects
    surface marks. Airborne, attached and settled droplets have separate timers.

03  Game emission
    Set shot amount, speed, burst timing, camera pour and strand physics.
    Set BurstCount to 0 to follow the game's timing. A fixed burst count uses
    BurstWindow and stops at the end of the animation.

04  Residual leakage
    Set the timing and probability of automatic leaks. This group also sets
    flow speed, strand count, gravity, sliding and breakage for residual flows,
    including mouth return and withdrawal. Automatic leak checks are separate.
    Optional AL Pregnancy integration scales the amount of residual fluid.

    Leak white transparency (%) defaults to 50. It affects the white layer
    of 3D residual flows independently of group 12. Surface marks are separate.
    Overlapping streams share opacity near their outlet and at deposits.
    A fresh leak can hit the wearer's clothing during the skin cooldown.
    Viscous damping defaults to 7 for leaks and 14 for shots. On first upgrade
    an old leak value of 24 changes to half the current shot setting.

    In groups 03 and 04, attachment and airborne lifetimes default to 300
    seconds. Set either timer to 0 to disable it.

    Groups 03 and 04 now contain the variation controls formerly in group 05.
    Existing group numbers are preserved for upgrades.

06  3D fluid
    Choose the base appearance, transparency, floor lifetime and Obi settings.
    Keep Obi collisions active is off by default. The game controls its own
    collider activation. Strand mode uses visible meshes for its impacts.
    Use group 12 to adjust the shape and lighting of individual strands.

07  Surface trails
    Adjust the size of marks on skin and hair, trail width and hair opacity.

08  Arousal and clothing wetness
    Set the arousal threshold, check interval and minimum clothing wetness
    and transparency.

09  Diagnostics
    Enable event logging when investigating a problem. It is off by default.

10  Strand simulation
    Switch between the strand solver and Obi. Switching clears moving fluid
    while keeping painted trails. Set the simulation frequency, solver
    iterations, step limit, inertia and damping.

11  Strand contact
    Choose which surfaces receive marks and how liquid pools, stretches
    between surfaces or comes loose during movement. See the examples below.
    Equipped accessories can catch and hold strands. An accessory hit does
    not paint the skin underneath or trigger a body hit. After an H scene,
    attachments resume on matching hair, garments and accessories when
    the same mesh layout is available again.

12  Strand appearance
    Adjust visual width, end shape, stretch thinning, wobble, highlights,
    refraction and mesh detail. Visual width leaves the physical radius unchanged.

    White transparency (%) controls the white tint on strands and droplets.
    A thick drop looks whiter than a narrow thread. The default is 0 for shots.
    Choose 0 for maximum white or 100 to remove the white layer completely.
    Highlights and refraction remain visible at 100. To hide ordinary 3D fluid,
    set 3D fluid transparency (%) in group 06 to 100.

    Leave Use native refraction off to use this surface. Enabling it together
    with Use original game appearance in group 06 selects the legacy shader,
    which bypasses white transparency. Refraction strength increases distortion
    gradually. Try 0.01 for a subtle effect or 0.1 for a stronger bend.
    At 0, the new surface keeps the tint and simulated highlights without
    requesting a camera background texture.

    This surface targets D3D11. It uses the opaque scene for refraction on
    base cameras. Overlay and preview cameras keep the tint and reflections.
    If the shader cannot load, the previous highlight profile is used.

13  Water gun
    Hold the trigger for a continuous jet in either mode. Clear water has
    no white tint or viscosity. Existing drops keep following the character
    while opening and closing the gun. Water covers the marks it hits and
    clears them as it dries.
    Paint water on skin and clothing (PaintSkin) is off by default. Turn
    it on to show new marks on the face, body and clothing. Both sprays wash the
    contacted area. Wetness and hit reactions keep their usual behavior.
    Turn off Use clear water particles to restore the original spray.

    The clear spray uses the same visible face, body, clothes, accessories,
    hair and ground collision rules as ordinary strands. Hair and ground
    follow groups 07 and 11. An intervening accessory, hair or wall can
    catch the water without registering a hit on the body behind it.

    Launch speed changes range and trajectory. Particle rate changes the
    number of hits per second and can affect wetness and reactions. Particle
    radius affects contact size. Width variation changes only the visible jet.
    The default spray uses 65.46% of the original rate, a radius of about
    2.21 mm, a gravity of 9.81 m/s² and six sides per cross section.

    Surface flow speed defaults to 0.18 m/s on a vertical surface and slows
    down on shallow slopes. Surface lifetime defaults to 1.5 seconds. Set it
    to 0 to remove water drops on impact. The clear jet and its runoff
    carry touched drops along for at most this long. The original spray
    rinses at impact. Texture drying follows the game's water timer.

    Tune highlights and refraction separately. Lower Water mesh sides or
    Water particle limit to reduce rendering work.

Optional face particles

    AL Expressions 0.1.12 controls when and where particle tears and saliva
    start. With strand mode enabled, the liquid solver follows the posed
    face triangles. Nearby attached drops can form pools with
    other liquid, including replacement water. These particles have no white
    tint. Water can also rinse texture tears. Turning strand mode off
    restores the expression plugin's own particle renderer.

Forming contact strands

    BridgeDistance       0.006550218 m    Contact detection distance
    BridgeSeparation     0.002 m          Separation to form a strand
    SplitFraction        0.5              Share of the donor's volume
    RegrownLength        0.08 m           Rest length of the new strand

The first distance starts tracking a nearby opposing surface. The second is
the increase in the gap from its closest approach. If the gap closes to 3 mm,
then opens to 5 mm, the default 2 mm separation is enough to start a strand.
The two surfaces can still be within the detection range. Motion of the drop
along a stationary surface does not count toward separation.

Set BridgeDistance to 0 to disable contact strands. Set BridgeSeparation to 0
to trigger on any actual opening. Set SplitFraction to 0 to disable both
contact strands and shedding from motion.

Viscosity in group 03 or 04 sets damping and a maximum connected length of
2 cm per unit. The defaults give 28 cm for shots and camera pours and 14 cm
for residual flows. At zero viscosity, particles do not hold a strand.
The solver measures along the bends of each strand. Over the limit, the
link breaks immediately and both pieces keep their liquid. Stretch ratio
and delay can cause an earlier break. Short surface trails are separate.

The donor must be an eligible attached droplet with enough volume and three
spare points in its outlet. It can start one branch at a time. A droplet that
has used up its ordinary sliding distance can still form a strand. A retained
bead in a pool and points created by a previous split cannot start new branches.

For timed leaks and withdrawal, touching drops share a branch when pooling
is enabled. While that branch is attached, the group cannot start another.
A free end hanging from a surface drops off after the stream's break delay.
The timer stops when both ends attach. The outlet uses RootReleaseDelay.
Overlapping packets and consecutive surface contacts use the liquid's
width without repeated bulges. Width multiplier still scales the result.

Pooling and movement

The active body skin meshes share one physical surface. Drops can slide
and pool across seams at the thighs, waist and upper arms. At close contact
a moving drop can transfer to nearby skin on the same character.

PoolVolume sets the total volume needed to start a pool (about 0.175 mL
by default).
Attached drops connect across a gap up to the smaller drop's radius.
Two drops with 3 mm radii can connect at a centre distance of 9 mm.
If A connects to B and B connects to C, all three volumes count once.
Different sources, batches, characters and opposite sides of a surface
can contribute. Each drop follows its original surface. Visual width and
fade affect the drawing only. Set PoolVolume to 0 to disable pooling.

A single drop at or above the threshold can flow by itself. A moving group
can continue below the threshold while connected. The leading drop stays
mobile. A smaller drop can stay behind at the trailing edge, based on the
direction of slide or, at rest, height. An old trail stays in place after
the moving liquid separates. Its volume counts again when a new drop or
another trail joins it.

Neighboring beads from a moving pool keep a thin film as they spread
apart. This film thins and breaks under large stretches or when washed.
It adds no fluid and leaves physical contact distances unchanged.

Trail bead spacing multiplier (PoolBeadSpacing) controls when the moving
group leaves the next 3D droplet. The default multiplier is about 0.1834.
For two droplets with 3 mm radii, the threshold is about 1.1 mm. Set the
multiplier to 1 for a spacing of 6 mm in this example. At 0, any separation
counts. Smaller values use up the same supply of droplets over a shorter
distance. The setting does not add particles or change painted marks.

SlideLimit applies only to independent droplets. Even a zero or exhausted
limit allows pooled liquid to run downhill. At zero SlideSpeed a flowing
pool uses its source's default speed. Ordinary limits apply again after
separation. ShedAcceleration controls when movement pulls material away.

On a nearly horizontal underside, gravity pulls the moving part of a leak
off the surface. The trail bead stays attached. The falling liquid keeps
its volume and can land elsewhere after ReattachDelay.

With PaintOnContact enabled, sliding droplets leave a skin trail using
SkinPaintRadius. Only dry pixels receive liquid. Crossing a wet mark keeps
its existing thickness. Washing or full evaporation frees that area again.

IdleDropLifetime removes a lone 3D droplet after 10 seconds at rest on a
character. Sliding, touching another droplet or joining a strand restarts
the timer. Set it to 0 to disable this extra timer. Normal lifetime limits
still apply. Removing a droplet leaves its painted marks intact.

Performance

The default particle limit per outlet is 800 for shots and 400 for residual
flows. Both strand limits default to 0, so only the particle limits apply.
Tears and saliva share a separate budget of 512 particles per character.
The water gun keeps its own default of 1,500 particles.
Lower the particle limits or simulation frequency to reduce CPU work. Lower
RenderSamples or TubeSides to reduce mesh detail. A full particle budget
can prevent new contact strands from forming.

Project and releases
https://github.com/rock-1995/AL_FluidDynamics/releases

Optional expression plugin
https://github.com/rock-1995/AL_Expressions
