using Character;
using Obi;

namespace AL_FluidDynamics;

// VisibleAll is the game's explicit character hide flag, not camera visibility.
internal static class CharacterVisibility
{
    private sealed class Hidden
    {
        internal IntPtr HitObject;
        internal readonly List<(ObiCollider Collider, bool Enabled)> Colliders = new();
    }
    private static readonly Dictionary<IntPtr, Hidden> hidden = new();

    internal static void Observe(Human human)
    {
        if (!Runtime.Alive(human) || WorldBodyCollisions.Owns(human)) return;
        if (!Plugin.Active || Runtime.Shown(human))
        {
            if (hidden.Remove(human.Pointer, out var previous)) Restore(previous);
            return;
        }
        var hit = human.Body?.GetChaHitCtrl();
        if (hidden.TryGetValue(human.Pointer, out var state) && state.HitObject == (hit?.Pointer ?? IntPtr.Zero)) return;
        if (Runtime.People.TryGetValue(human.Pointer, out var person)) PhysicalDrips.Hide(person);
        var parts = hit?.objList;
        if (parts == null) return;
        if (state == null)
            hidden.Add(human.Pointer, state = new());
        state.HitObject = hit.Pointer;
        foreach (var part in parts)
        {
            var collider = part?.obiCollider;
            if (collider == null || !collider.enabled) continue;
            if (!state.Colliders.Any(pair => pair.Collider == collider)) state.Colliders.Add((collider, true));
            collider.enabled = false;
        }
    }
    private static void Restore(Hidden state)
    {
        foreach (var pair in state.Colliders)
            if (pair.Collider != null) pair.Collider.enabled = pair.Enabled;
    }
    internal static void Clear()
    {
        foreach (var state in hidden.Values) Restore(state);
        hidden.Clear();
    }
}
