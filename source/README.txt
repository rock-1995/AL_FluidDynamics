AL Fluid Dynamics 0.1.64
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
after the rename. Resetting an entry restores the 0.1.64 default for that entry.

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

    The attachment and airborne lifetimes in groups 03 and 04 default to
    300 seconds (5 minutes). A saved value of 0 keeps that timer unlimited.
    Reset those four entries to use the new defaults after upgrading. Group
    06 controls floor droplets separately. Particle limits can remove older
    droplets sooner.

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
contact strands and shedding from motion. The stretch ratio and delay in the
source group control breakage after a strand forms.

The donor must be an eligible attached droplet with enough volume and three
spare points in its outlet. It can start one branch at a time. A droplet that
has used up its ordinary sliding distance can still form a strand. A retained
bead in a pool and points created by a previous split cannot start new branches.

Pooling and movement

PoolVolume sets the volume needed to start a pool. At the default 0.3 mL,
touching droplets on the same side of one surface can start flowing together.
One bead stays behind. The outer layers move faster than the inner layers.
The moving drops can leave more beads even below the starting volume as long
as they still touch each other. Set PoolVolume to 0 to disable pooling.

Trail bead spacing multiplier (PoolBeadSpacing) controls when the moving
group leaves the next 3D droplet. The default of 0.5 makes the beads overlap.
For two droplets with 3 mm radii, the threshold is 3 mm. Set it to 1 for
the previous spacing of 6 mm in this example. At 0, any separation
counts. Smaller values use up the same supply of droplets over a shorter
distance. The setting does not add particles or change painted marks.

SlideSpeed controls downhill motion. A flowing pool can travel past a positive
SlideLimit. A zero SlideLimit locks sliding. ShedAcceleration controls when
movement pulls material away from a surface.

Performance

The default particle limit per outlet is 800 for shots and 400 for residual
flows. Both strand limits default to 0, so only the particle limits apply.
Lower the particle limits or simulation frequency to reduce CPU work. Lower
RenderSamples or TubeSides to reduce mesh detail. A full particle budget
can prevent new contact strands from forming.

Project and releases
https://github.com/rock-1995/AL_FluidDynamics
