using AL.H;
using AL.H.List;
using UnityEngine;

namespace AL_FluidDynamics;

// One schedule per outside emitter. The animator identifies the action and
// its pauses. The configured window uses scaled game seconds across clips.
internal static class StrandBursts
{
    private static readonly List<Burst> active = new();
    private static int nextId;
    internal static int PendingCount => active.Sum(b => b.Count - b.Fired);

    private sealed class Burst
    {
        internal ObiEmitterCtrl Source;
        internal PersonState Owner, Sender;
        internal int Route, Count, Fired;
        internal HScene Scene;
        internal IntPtr Controller;
        internal Animator Animator;
        internal int StartHash, MainHash;
        internal bool InMain;
        internal float Progress;
        internal int Id, LastFrame;
        internal double LastTick, LastFire, Elapsed, NextDue, Window;
        // One slot per shot. Slot zero starts immediately and the final slot
        // leaves one interval before the end of the window.
        internal double Interval => Window / Count;

        internal void Fire(double now)
        {
            Fired++;
            LastFrame = Time.frameCount;
            if (Plugin.Debug.Value)
                Plugin.Trace($"Outside shot batch={Id} {Fired}/{Count} frame={LastFrame} t={now:F4} dt={(Fired == 1 ? 0 : now - LastFire):F4} elapsed={Elapsed:F4} state={(InMain ? MainHash : StartHash)}.");
            LastFire = now;
            StrandRuntime.PlayGame(Owner, Route, Source, Sender, false);
        }

        internal bool Step(double now, bool checkOnly = false)
        {
            if (Scene == null || Scene.IsEnded || Scene.IsDisposed || Source._parent == null ||
                (Scene.Controller?.Pointer ?? IntPtr.Zero) != Controller) return false;
            double delta = now - LastTick;
            bool advancing = true;
            if (StartHash != 0)
            {
                if (Animator == null || !Animator.isActiveAndEnabled) return false;
                var state = Animator.GetCurrentAnimatorStateInfo(0);
                bool main = state.m_Name == MainHash;
                if (!main && (state.m_Name != StartHash || InMain)) return false;
                // A duplicate Play can precede this frame's animator update.
                // Only the scheduled simulation advances the clock.
                if (checkOnly) return true;
                advancing = main != InMain || state.m_NormalizedTime != Progress;
                InMain = main;
                Progress = state.m_NormalizedTime;
            }
            else if (checkOnly)
                return Fired < Count || Elapsed + delta < Window || LastFrame == Time.frameCount;
            LastTick = now;
            if (!advancing || delta <= 0) return true;
            Elapsed += delta;
            if (Fired < Count && Elapsed >= NextDue && LastFrame != Time.frameCount)
            {
                // Preserve sub-frame timing across ordinary ticks. A hitch that
                // skips a whole interval restarts the spacing at this shot.
                NextDue = (delta >= Interval ? Elapsed : NextDue) + Interval;
                Fire(now);
            }
            // Hold the completed batch until the motion exits, including loops.
            return StartHash != 0 || Fired < Count || Elapsed < Window || LastFrame == Time.frameCount;
        }
    }

    internal static void Play(PersonState owner, int route, ObiEmitterCtrl source, PersonState sender, SiruObiInfo recipe)
    {
        var scene = source._scene;
        var controller = scene.Controller;
        double now = Time.timeAsDouble;
        for (int i = active.Count - 1; i >= 0; i--)
        {
            var current = active[i];
            if (current.Source.Pointer != source.Pointer) continue;
            if (current.Scene == scene && current.Controller == (controller?.Pointer ?? IntPtr.Zero) &&
                current.Step(now, checkOnly: true)) return;
            active.RemoveAt(i);
        }
        var burst = new Burst
        {
            Source = source, Scene = scene, Owner = owner, Sender = sender, Route = route,
            Controller = controller?.Pointer ?? IntPtr.Zero, Count = StrandConfig.BurstCount.Value,
            Id = ++nextId, LastTick = now, Window = StrandConfig.BurstWindow.Value
        };
        // The game's ordinary and S variants are alternate cues, not two
        // pulses. The som recipes cue at the end of ST, hou at its beginning.
        var actors = controller?.Controllers;
        var animator = actors != null && actors.Length > 0 ? actors[0]?.Animator : null;
        if (animator != null && animator.isActiveAndEnabled && recipe.ShootInfos != null)
        {
            var state = animator.GetCurrentAnimatorStateInfo(0);
            foreach (var cue in recipe.ShootInfos)
            {
                if (cue.StateHash != state.m_Name || cue.Inside) continue;
                bool special = cue.StateHash == Animator.StringToHash("SOrgasmM_OUT_ST");
                if (!special && cue.StateHash != Animator.StringToHash("OrgasmM_OUT_ST")) continue;
                burst.Animator = animator;
                burst.StartHash = cue.StateHash;
                burst.MainHash = Animator.StringToHash(special ? "SOrgasmM_OUT" : "OrgasmM_OUT");
                burst.Progress = state.m_NormalizedTime;
                break;
            }
        }
        active.Add(burst);
        if (Plugin.Debug.Value)
            Plugin.Trace($"Outside burst source={source.Pointer}, count={burst.Count}, state={burst.StartHash}, progress={burst.Progress}, batch={burst.Id}, window={burst.Window:F4}, interval={burst.Interval:F4}.");
        burst.NextDue = burst.Interval;
        burst.Fire(now);
    }

    internal static void Tick()
    {
        if (active.Count == 0) return;
        if (!StrandRuntime.Enabled || !Plugin.IncludeGameFlows.Value || Plugin.GameAmount.Value == 0 ||
            StrandConfig.BurstCount.Value == 0 || Runtime.Ending)
        { Clear(); return; }
        double now = Time.timeAsDouble;
        for (int i = active.Count - 1; i >= 0; i--)
            if (!active[i].Step(now)) active.RemoveAt(i);
    }

    // Stop and Dispose explicitly cancel future slots. CancelShoot only ends
    // one native PlayAsync token and is deliberately not a burst boundary.
    internal static bool Stop(IntPtr source)
    {
        for (int i = active.Count - 1; i >= 0; i--)
        {
            if (active[i].Source.Pointer != source) continue;
            active.RemoveAt(i);
            return true;
        }
        return false;
    }

    internal static void Hide(PersonState p) => active.RemoveAll(b => b.Sender == p || b.Owner == p);
    internal static void Clear() => active.Clear();
}
