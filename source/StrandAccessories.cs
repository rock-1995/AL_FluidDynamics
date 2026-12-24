using UnityEngine;

namespace AL_FluidDynamics;

internal static partial class StrandCollision
{
    // Accessory slots are separate from hair and the native fluid canvases.
    // Resolve their hierarchy once per equipped item, including hidden variants.
    private sealed class AccessoryItem
    {
        internal readonly GameObject Root;
        internal readonly int Category, Id;
        internal readonly List<(Renderer Source, CanvasStore.StrandSlot Slot)> Targets = new();

        internal bool Matches(GameObject root, int category, int id)
        {
            if (Root != root || Category != category || Id != id || Targets.Count == 0) return false;
            foreach (var target in Targets)
                if (target.Source == null) return false;
            return true;
        }

        internal AccessoryItem(PersonState person, int index, GameObject root, int category, int id)
        {
            Root = root;
            Category = category;
            Id = id;
            var origin = root.transform;
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var skin = renderer.TryCast<SkinnedMeshRenderer>();
                if (skin == null && renderer.TryCast<MeshRenderer>() == null) continue;
                var mesh = skin != null ? skin.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null) continue;

                // Sibling indices distinguish repeated mesh instances in one item.
                // VisibleSurface checks the actual vertex layout on replacement.
                string path = renderer.name;
                for (var t = renderer.transform; t != null && t != origin; t = t.parent)
                    path = t.GetSiblingIndex() + "/" + path;
                string key = $"{person.Key}/acs/{index}/{category}/{id}/{path}/{mesh.name}";
                Targets.Add((renderer, CanvasStore.StrandSlot.ForAccessory(key)));
            }
        }
    }

    private sealed class AccessorySet
    {
        internal bool Seen;
        internal AccessoryItem[] Slots = Array.Empty<AccessoryItem>();
        internal readonly List<AccessoryItem> Equipped = new();
    }

    private static readonly Dictionary<PersonState, AccessorySet> accessories = new();
    private static AccessorySet waterAccessories;
    private static readonly HashSet<IntPtr> waterAccessoryRenderers = new();
    private static readonly Dictionary<string, Renderer> accessoryByKey = new();
    private static readonly HashSet<IntPtr> accessoryRenderers = new();
    private static readonly List<PersonState> missingAccessories = new();

    internal static void BeginAccessoryDiscovery()
    {
        accessoryByKey.Clear();
        accessoryRenderers.Clear();
        foreach (var set in accessories.Values) set.Seen = false;
    }

    internal static void DiscoverAccessories(PersonState person) => DiscoverAccessories(person, null);

    internal static void CollectWaterAccessories(PersonState person)
    {
        waterAccessoryRenderers.Clear();
        DiscoverAccessories(person, waterAccessories ??= new());
    }

    internal static void ClearWaterAccessories()
    {
        waterAccessoryRenderers.Clear();
        waterAccessories = null;
    }

    private static void DiscoverAccessories(PersonState person, AccessorySet water)
    {
        if (water == null && !Available(person)) return;
        var items = person.Human.Acs?.Accessories;
        if (items == null) return;
        var set = water;
        if (set == null)
        {
            if (!accessories.TryGetValue(person, out set)) accessories[person] = set = new();
            if (set.Seen) return; // Two native models can temporarily share the same actor.
            set.Seen = true;
            set.Equipped.Clear();
        }
        if (set.Slots.Length != items.Length) Array.Resize(ref set.Slots, items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var root = item?.Obj;
            if (root == null) { set.Slots[i] = null; continue; }
            var info = item.Info;
            int category = info?.Category ?? -1, id = info?.Id ?? -1;
            var known = set.Slots[i];
            if (known == null || !known.Matches(root, category, id))
                set.Slots[i] = known = new AccessoryItem(person, i, root, category, id);
            if (water != null)
            {
                // Non-readable rigid meshes need the same geometry reader as
                // ordinary accessories, even without the ordinary slot map.
                foreach (var target in known.Targets) waterAccessoryRenderers.Add(target.Source.Pointer);
                CollectAccessory(person, known);
                continue;
            }
            set.Equipped.Add(known);
            foreach (var target in known.Targets)
            {
                accessoryByKey[target.Slot.Key] = target.Source;
                accessoryRenderers.Add(target.Source.Pointer);
            }
        }
    }

    internal static void EndAccessoryDiscovery()
    {
        foreach (var (person, set) in accessories)
            if (!set.Seen) missingAccessories.Add(person);
        foreach (var person in missingAccessories) accessories.Remove(person);
        missingAccessories.Clear();
    }

    // Add shares visibility checks and per-frame renderer deduplication with
    // clothing and hair. Empty slots are never traversed by a collision query.
    private static void CollectAccessorySurfaces()
    {
        foreach (var (person, set) in accessories)
        {
            if (set.Equipped.Count == 0 || !Collectible(person)) continue;
            foreach (var item in set.Equipped) CollectAccessory(person, item);
        }
    }

    private static void CollectAccessory(PersonState person, AccessoryItem item)
    {
        foreach (var target in item.Targets)
            Add(target.Source, person, false, slot: target.Slot);
    }

    internal static Renderer ResolveAccessory(string key) => accessoryByKey.GetValueOrDefault(key);

    internal static bool IsAccessory(Renderer renderer) =>
        renderer is not null && (accessoryRenderers.Contains(renderer.Pointer) ||
            waterAccessoryRenderers.Contains(renderer.Pointer));

    private static void ClearAccessories()
    {
        ClearWaterAccessories();
        accessories.Clear();
        accessoryByKey.Clear();
        accessoryRenderers.Clear();
        missingAccessories.Clear();
    }
}
