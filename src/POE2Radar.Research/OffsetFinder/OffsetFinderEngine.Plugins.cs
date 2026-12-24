using System.Text.RegularExpressions;
using POE2Radar.Core;
using POE2Radar.Core.Game;

namespace POE2Radar.Research.OffsetFinder;

/// <summary>The offsets of the helpers: items and prices, stats, icons, ritual, Sekhema, runecraft, expedition, Atlas details.</summary>
internal sealed partial class OffsetFinderEngine
{
    private static readonly Regex StatName = new(@"^[!-~]{3,}$", RegexOptions.Compiled);
    private static readonly Regex Identifier = new(@"^[A-Za-z][A-Za-z0-9_ ]{2,80}$", RegexOptions.Compiled);

    private readonly Dictionary<string, List<nint>> _components = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _statRows = new(StringComparer.Ordinal);
    private List<nint> _entities = [];
    private List<nint> _items = [];
    private readonly Dictionary<nint, int> _ids = [];

    /// <summary>
    /// Layout details the search itself builds on (list strides, first members of small structs). They are only checked,
    /// not searched for, so a patch that moves one of them needs a new version.
    /// </summary>
    internal static bool IsCheckedOnly(string name) => name.Split('.')[0] is "GameState" or "EntityDetails" or "ComponentLookUp"
            or "Vital" or "Terrain" or "TileStructure" or "TgtFileStruct" or "MapParent" or "ServerIcon" or "StatusEffect" or "ModVectors"
            or "InventoryArrayEntry" or "InventoryItemStruct"
        || name is "Entity.EntityDetailsPtr" or "Entity.ComponentList" or "Life.Owner" or "Render.Owner" or "UiElement.Self" or "UiElement.Children" or "UiElement.ChildrenEnd"
            or "Animated.ModelFile" or "Animated.FileName" or "BaseComponent.RowDisplayName" or "BaseItemRow.Metadata" or "BaseItemRow.ArtPath"
            or "StateMachine.StatesTable" or "StateMachine.StateStructSize" or "StateMachine.ListenerVec" or "StateMachine.Used"
            or "RuneStation.Owner" or "RuneStation.AnchorTable" or "RuneStation.RuneStride"
            or "AtlasNode.DataStorage" or "AtlasNode.DataModel" or "AtlasRow.HeadlineName" or "AtlasRow.MapCategory" or "AtlasRow.ContentId" or "AtlasRow.AreaName"
            or "AtlasGraph.EdgeStride" or "AtlasGraph.EdgeSourceOff" or "AtlasGraph.EdgeTargetOff" or "AtlasGraph.RitualCandEntryStride"
            or "AtlasGraph.RitualStatsEntryStride" or "AtlasGraph.RitualStatsId" or "AtlasGraph.RitualStatsValue"
            or "AtlasGraph.RitualStatsRootNext" or "AtlasGraph.RitualStatsVec"
            or "Sekhema.FloorLayers" or "Sekhema.FloorClassifications" or "Sekhema.FloorChoices" or "Sekhema.FloorCounter"
            or "Sekhema.LayerStride" or "Sekhema.RoomStride" or "Sekhema.ClassificationStride" or "Sekhema.FloorObjectVariantFlag";

    private void FindHelpers(nint root)
    {
        CollectEntities();
        CheckBasics(root);
        FindItems();
        FindStats();
        FindEntityComponents();
        FindMonolith();
        FindExpedition();
        FindMouseOver();
        if (root != 0) FindWindows(root);
    }

    private void CollectEntities()
    {
        _components.Clear();
        _ids.Clear();
        _entities = [.. EntitiesOf(Poe2.AreaInstance.AwakeEntities).Concat(EntitiesOf(Poe2.AreaInstance.SleepingEntities)).Distinct()];
        foreach (var entity in _entities.Append(_player).Distinct())
            foreach (var (name, component) in Components(entity))
                if (component != 0)
                    (_components.TryGetValue(name, out var list) ? list : _components[name] = []).Add(component);
    }

    private List<nint> EntitiesOf(int mapOffset)
    {
        var result = new List<nint>();
        var head = Ptr(_area + mapOffset);
        if (head == 0) return result;
        var seen = new HashSet<nint> { head };
        var stack = new Stack<nint>([Ptr(head + Poe2.StdMapNode.Parent)]);
        while (stack.Count > 0 && result.Count < 6000)
        {
            var node = stack.Pop();
            if (node == 0 || !seen.Add(node)) continue;
            if (Ptr(node + Poe2.StdMapNode.ValueEntityPtr) is var entity && entity != 0)
            {
                result.Add(entity);
                _ids[entity] = Int(node + Poe2.StdMapNode.KeyId);
            }
            stack.Push(Ptr(node + Poe2.StdMapNode.Left));
            stack.Push(Ptr(node + Poe2.StdMapNode.Right));
        }
        return result;
    }

    private void CheckBasics(nint root)
    {
        Check(true, "your character was found with it",
            "GameState.CurrentStatePtr", "GameState.States", "GameState.StateSlotStride", "Entity.EntityDetailsPtr", "Entity.ComponentList",
            "EntityDetails.Name", "EntityDetails.ComponentLookUpPtr", "ComponentLookUp.NameAndIndexBucket", "ComponentLookUp.EntryStride");
        // The entity list is sorted by id, so it holds every id as well.
        Set("Entity.Id", Scan(0x18, 0x200, 4, o => _ids.Count > 5 && _ids.Take(100).All(i => Int(i.Key + o) == i.Value)), "same id as in the entity list");

        var own = Components(_player);
        if (own.TryGetValue("Life", out var life))
        {
            var (max, current) = (Int(life + Poe2.Life.Health + Poe2.Vital.Max), Int(life + Poe2.Life.Health + Poe2.Vital.Current));
            Check(max is > 0 and < 1000000 && current > 0 && current <= max * 3L, $"life {current} of {max}", "Vital.Max", "Vital.Current");
            Check(Ptr(life + Poe2.Life.Health + Poe2.Vital.LifePtr) == life, "points back to its component", "Vital.LifePtr");
            Check(Ptr(life + Poe2.Life.Owner) == _player, "points back to your character", "Life.Owner");
        }
        if (own.TryGetValue("Render", out var render)) Check(Ptr(render + Poe2.Render.Owner) == _player, "points back to your character", "Render.Owner");

        if (IsUsable("AreaInstance.TerrainMetadata"))
        {
            var terrain = _area + Poe2.AreaInstance.TerrainMetadata;
            Check(true, "the walkable grid was read with it", "Terrain.TotalTiles", "Terrain.GridWalkableData", "Terrain.BytesPerRow");
            var tile = Ptr(terrain + Poe2.Terrain.TileDetailsPtr);
            var path = WideString(Ptr(tile + Poe2.TileStructure.TgtFilePtr) + Poe2.TgtFileStruct.TgtPath);
            Check(path.Contains(".tdt", StringComparison.OrdinalIgnoreCase), "tile file names", "Terrain.TileDetailsPtr", "TileStructure.TgtFilePtr", "TgtFileStruct.TgtPath");
            Check(IsUsable("Render.TerrainHeight"), "ground height matches your character", "Terrain.TileHeightMultiplier",
                "TileStructure.SubTileDetailsPtr", "TileStructure.TileHeight", "TileStructure.RotationSelector");
        }

        string[] icon = [.. Names("ServerIcon")];
        if (new Poe2Live(reader, _slot).ServerMinimapIcons(_area) is { Count: > 0 } icons)
            Check(icons.Any(i => i.Name.Length > 2), $"{icons.Count} map icons from the server", icon);
        else Needs("load into a map with quest or league icons", icon);

        if (root == 0) return;
        Check(true, "the UI was read with it", "UiElement.Self", "UiElement.Children", "UiElement.ChildrenEnd");
        Check(IsUsable("MapUiElement.DefaultShift"), "the map was read with it", "MapParent.LargeMapPtr", "MapParent.MiniMapPtr");
    }

    // ── items ───────────────────────────────────────────────────────────────

    private void FindItems()
    {
        _items = [];
        var server = Ptr(_area + Poe2.AreaInstance.ServerDataPtr);
        foreach (var players in Scan(0, 0x200, 8, o => VectorCount(server + o, 8) is >= 1 and <= 64 && Ptr(Ptr(server + o)) != 0))
        {
            var data = Ptr(Ptr(server + players));
            var lists = Scan(0x80, 0x900, 8, o => IsInventoryList(data + o));
            if (lists.Count == 0) continue;
            Set("ServerData.PlayerDataVector", [players], "leads to your inventories");
            Set("PlayerData.Inventories", lists, "numbered list of your inventories");
            Check(true, "your inventories were read with it", [.. Names("InventoryArrayEntry")]);

            var first = Ptr(data + lists[0]);
            var bags = Enumerable.Range(0, (int)Math.Min(VectorCount(data + lists[0], Poe2.InventoryArrayEntry.Stride), 200))
                .Select(i => Ptr(first + i * Poe2.InventoryArrayEntry.Stride + Poe2.InventoryArrayEntry.InventoryPtr)).Where(b => b != 0).ToList();
            var known = bags.Take(12).ToList();
            var slots = Scan(0x80, 0x300, 8, o => known.Count(b => FirstItem(b + o) != 0) >= Math.Min(2, known.Count)
                && known.All(b => VectorCount(b + o, 8) is >= 0 and <= 4096));
            Set("InventoryStruct.ItemList", slots, "item slots of your inventories");
            if (slots.Count == 0) return;
            Check(true, "your items were read with it", "InventoryItemStruct.ItemEntity");
            Set("InventoryStruct.TotalBoxes", Scan(0x80, 0x300, 4, o => known.All(b =>
                Int(b + o) is >= 1 and <= 60 and var x && Int(b + o + 4) is >= 1 and <= 60 and var y && x * y == VectorCount(b + slots[0], 8))),
                "width × height equals the number of slots");
            foreach (var bag in bags)
                foreach (var slot in Pointers(Ptr(bag + slots[0]), 0, (int)Math.Min(VectorCount(bag + slots[0], 8), 1200) * 8))
                    if (Ptr(slot.Value + Poe2.InventoryItemStruct.ItemEntity) is var item && Metadata(item).StartsWith("Metadata/Items", StringComparison.Ordinal)) _items.Add(item);
            _items = [.. _items.Distinct().Take(600)];
            break;
        }

        const string need = "carry a few items";
        var parts = _items.Select(Components).ToList();
        List<nint> Of(string component) => [.. parts.Select(p => p.GetValueOrDefault(component)).Where(c => c != 0)];

        SetOrNeed("RenderItemComponent.ResourcePath", Each(Of("RenderItem"), 0x10, 0x100, 8, 0.95, (b, o) => Text((nint)At<long>(b, o)).EndsWith(".dds", StringComparison.OrdinalIgnoreCase)), "item art path", need);
        var names = Each(Of("Base"), 0x10, 0x100, 8, 0.5, (b, o) => IsLabel(Text(Ptr((nint)At<long>(b, o) + Poe2.BaseComponent.RowDisplayName))));
        SetOrNeed("BaseComponent.NameRow", names.Take(1), "item base name", need);
        CheckOrNeed(names.Count > 0, "item base name", need, "BaseComponent.RowDisplayName");
        FindBaseItems(Of("Base"));

        var stacks = Of("Stack");
        SetOrNeed("StackComponent.Count", stacks.Count < 3 ? [] : Each(stacks, 0x10, 0x40, 4, 1, (b, o) => At<int>(b, o) is >= 1 and <= 50000 && !(o % 8 == 4 && IsHeap((nint)At<long>(b, o - 4)))), "stack size", "carry stacks of currency");
        var quality = Of("Quality");
        SetOrNeed("QualityComponent.Value", Each(quality, 0x10, 0x40, 4, 1, (b, o) => At<int>(b, o) is >= 0 and <= 100)
            .Where(o => quality.Any(q => Int(q + o) >= 5)), "item quality", "carry items with quality");
        FindItemMods(Of("Mods"));
    }

    private nint FirstItem(nint vector)
    {
        var count = VectorCount(vector, 8);
        if (count is < 1 or > 4096) return 0;
        foreach (var (_, slot) in Pointers(Ptr(vector), 0, (int)Math.Min(count, 200) * 8))
            if (Ptr(slot + Poe2.InventoryItemStruct.ItemEntity) is var item && item != 0)
                return Metadata(item).StartsWith("Metadata/Items", StringComparison.Ordinal) ? item : 0;
        return 0;
    }

    private bool IsInventoryList(nint at)
    {
        if (VectorCount(at, Poe2.InventoryArrayEntry.Stride) is < 8 or > 4096) return false;
        var first = Ptr(at);
        return Enumerable.Range(0, 8).All(i => Int(first + i * Poe2.InventoryArrayEntry.Stride + Poe2.InventoryArrayEntry.Id) == i + 1
            && Ptr(first + i * Poe2.InventoryArrayEntry.Stride + Poe2.InventoryArrayEntry.InventoryPtr) != 0);
    }

    /// <summary>The game's table of base items: every item's name row links to its row, followed by the table.</summary>
    private void FindBaseItems(List<nint> bases)
    {
        const string need = "carry a few items";
        foreach (var component in bases.Take(20))
            foreach (var (offset, row) in Pointers(Ptr(component + Poe2.BaseComponent.NameRow), 0, 0x100))
            {
                if (!Text(Ptr(row)).StartsWith("Metadata/Items", StringComparison.Ordinal)) continue;
                var table = Ptr(Ptr(component + Poe2.BaseComponent.NameRow) + offset + 8);
                if (!Text(Ptr(table + 8)).EndsWith("BaseItemTypes.dat", StringComparison.Ordinal)) continue;

                bool IsRow(nint at) => Text(Ptr(at)).StartsWith("Metadata/", StringComparison.Ordinal);
                var rows = Scan(0x10, 0x80, 8, o => IsRow(Ptr(Ptr(table + o))));
                if (rows.Count == 0) return;
                var (first, end) = (Ptr(Ptr(table + rows[0])), Ptr(Ptr(table + rows[0]) + 8));
                Set("BaseItemRow.TableRows", rows, "rows of the base item table");
                // Rows are packed, so their size does not have to be a multiple of 8.
                var stride = Scan(0x40, 0x400, 1, s => (end - first) % s == 0 && Enumerable.Range(1, 5).All(i => IsRow(first + i * s))).Take(1).ToList();
                if (stride.Count == 0) return;
                Set("BaseItemRow.Stride", stride, $"{(end - first) / stride[0]} base items in a row");
                Check(true, "base item ids", "BaseItemRow.Metadata");

                var count = (int)((end - first) / stride[0]);
                List<nint> sample = [.. Enumerable.Range(0, 60).Select(i => first + (nint)(count / 60 * i) * stride[0])];
                Set("BaseItemRow.Name", Each(sample, 8, stride[0] - 8, 1, 0.9, (b, o) => IsLabel(Text((nint)At<long>(b, o)))).Take(1), "base item name");
                var art = Each(sample, 8, stride[0] - 8, 1, 0.8, (b, o) => Text(Ptr((nint)At<long>(b, o) + Poe2.BaseItemRow.ArtPath)).EndsWith(".dds", StringComparison.OrdinalIgnoreCase));
                Set("BaseItemRow.Art", art.Take(1), "base item art");
                Check(art.Count > 0, "base item art", "BaseItemRow.ArtPath");
                return;
            }
        Needs(need, [.. Names("BaseItemRow")]);
    }

    private void FindItemMods(List<nint> mods)
    {
        const string need = "carry a few magic or rare items";
        var at = ModLists(mods);
        SetOrNeed("ModsComponent.Mods", at, "lists of item modifiers", need);
        CheckOrNeed(at.Count > 0, "modifier names", need, [.. Names("ModVectors")]);
        var rarity = at.Count == 0 ? [] : Each(mods, Math.Max(8, at[0] - 0x30), at[0], 4, 1, (b, o) => At<int>(b, o) is >= 0 and <= 3)
            .Where(o => mods.Select(m => Int(m + o)).Distinct().Count() >= 3).ToList();
        SetOrNeed("ModsComponent.Rarity", rarity, "normal to unique on your items", "carry normal, magic and rare items");
        if (rarity.Count > 0) Derive("ModsComponent.Identified", "ModsComponent.Rarity");
        else Needs("carry normal, magic and rare items", "ModsComponent.Identified");
        SetOrNeed("ModsComponent.StatsFromMods", at.Count == 0 ? [] : Scan(at[0] + 0x78, at[0] + 0x200, 8, o =>
                mods.All(m => VectorCount(m + o, 8) is >= 0 and <= 256) && mods.Count(m => IsRising(m + o, 2)) >= 3)
            .OrderByDescending(o => mods.Count(m => IsRising(m + o, 1))).Take(1), "stats given by the modifiers", need);

        // Modifier rows link to rows of the stats table, which holds every stat by name.
        if (at.Count == 0) return;
        foreach (var row in mods.SelectMany(m => ModRows(m + at[0])).Distinct().Take(40))
            for (var o = 8; o < 0x60; o++)
                if (Ptr(row + o) is var stat && stat != 0 && IsStatRow(stat) && FindStatTable(stat)) return;
    }

    /// <summary>Offsets where five modifier lists follow each other; the one that explains most modifiers.</summary>
    private List<int> ModLists(List<nint> components)
    {
        if (components.Count == 0) return [];
        var hits = Scan(0x40, 0x200, 8, o => components.All(c => Enumerable.Range(0, 5).All(i => VectorCount(c + o + i * 0x18, Poe2.ModVectors.EntryStride) is >= 0 and <= 64)))
            .Select(o => (Offset: o, Mods: components.Sum(c => ModRows(c + o).Count()))).Where(h => h.Mods >= 3).ToList();
        return hits.Count == 0 ? [] : [hits.Where(h => h.Mods == hits.Max(x => x.Mods)).Min(h => h.Offset)];
    }

    private IEnumerable<nint> ModRows(nint lists)
    {
        for (var i = 0; i < 5; i++)
            for (var m = 0; m < Math.Min(VectorCount(lists + i * 0x18, Poe2.ModVectors.EntryStride), 64); m++)
                if (Ptr(Ptr(lists + i * 0x18) + m * Poe2.ModVectors.EntryStride + 0x28) is var row && Identifier.IsMatch(Text(Ptr(row)))) yield return row;
    }

    // ── stats ───────────────────────────────────────────────────────────────

    private bool IsStatRow(nint row) => StatName.IsMatch(Text(Ptr(row))) && Text(Ptr(row)).Contains('_');

    private bool FindStatTable(nint row)
    {
        var stride = Scan(0x20, 0x200, 2, s => Enumerable.Range(1, 4).All(i => StatName.IsMatch(Text(Ptr(row + i * s))) && StatName.IsMatch(Text(Ptr(row - i * s)))));
        if (stride.Count == 0) return false;
        progress?.Invoke("Reading the stat names…");
        var first = row;
        while (StatName.IsMatch(Text(Ptr(first - stride[0])))) first -= stride[0];
        var rows = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; Text(Ptr(first + (nint)i * stride[0])) is var name && StatName.IsMatch(name); i++) rows.TryAdd(name, i);
        if (rows.Count < 5000) return false;

        foreach (var (field, name) in Poe2.GameStatIds.Names)
            if (rows.TryGetValue(name, out var at)) Set($"GameStatIds.{field}", [at + 1], $"row of {name}");
        foreach (var name in AtlasRitualPrediction.StatNames())
            if (rows.TryGetValue(name, out var at)) _statRows[name] = at;
        return true;
    }

    private void FindStats()
    {
        const string need = "carry a few magic or rare items";
        Needs(need, [.. Names("GameStatIds")]);
        string[] fields = ["Sekhema.StatsChangedByItemsPtr", "Sekhema.StatsChangedByBuffsPtr", "Sekhema.StatsVectorInContainer"];
        if (IsUsable("GameStatIds.MaximumLife") && Components(_player).TryGetValue("Stats", out var stats))
            foreach (var (offset, container) in Pointers(stats, 0x80, 0x400))
            {
                var lists = Scan(0x40, 0x200, 8, o => IsRising(container + o, 20) && HasStat(container + o, Poe2.GameStatIds.MaximumLife));
                if (lists.Count == 0) continue;
                Set(fields[0], [offset], "your stats from items, with your maximum life");
                Set(fields[2], lists, "list of stats with rising ids");
                Derive(fields[1], fields[0]);
                return;
            }
        Needs("wear your gear", fields);
    }

    private bool HasStat(nint vector, int id)
    {
        var block = Block(Ptr(vector), (int)Math.Min(VectorCount(vector, 8), 4096) * 8);
        for (var i = 0; i + 8 <= block.Length; i += 8)
            if (At<int>(block, i) == id) return true;
        return false;
    }

    /// <summary>A list of {id, value} with rising ids.</summary>
    private bool IsRising(nint vector, int atLeast)
    {
        var count = VectorCount(vector, 8);
        if (count < atLeast || count is < 1 or > 32768) return false;
        var block = Block(Ptr(vector), (int)Math.Min(count, 200) * 8);
        var last = 0;
        for (var i = 0; i + 8 <= block.Length; i += 8)
        {
            if (At<int>(block, i) is var id && (id <= last || id > 100000)) return false;
            last = id;
        }
        return last > 0;
    }

    // ── entities ────────────────────────────────────────────────────────────

    private void FindEntityComponents()
    {
        List<nint> Of(string name) => _components.TryGetValue(name, out var list) ? list : [];

        SetOrNeed("MinimapIcon.IconRow", Each(Of("MinimapIcon"), 0x10, 0x100, 8, 0.9, (b, o) => Identifier.IsMatch(Text(Ptr((nint)At<long>(b, o))))), "map icon name", "stand near something with a map icon");
        if (IsUsable("MinimapIcon.IconRow")) Derive("MinimapIcon.CompletedState", "MinimapIcon.IconRow");
        else Needs("stand near something with a map icon", "MinimapIcon.CompletedState");

        var animated = Each(Of("Animated"), 0x100, 0x800, 8, 0.7, (b, o) =>
            WideString(Ptr((nint)At<long>(b, o) + Poe2.Animated.ModelFile) + Poe2.Animated.FileName).Contains(".ao", StringComparison.OrdinalIgnoreCase));
        // In maps, objects hold names of other models as well. In the hideout only the right place is left.
        Unsure("Animated.Model", animated, "model file name", "scan in your hideout, near its decorations");
        CheckOrNeed(animated.Count > 0, "model file name", "stand near some objects", "Animated.ModelFile", "Animated.FileName");

        var buffs = Each(Of("Buffs"), 0x80, 0x400, 8, 0.01, (b, o) => IsBuffList(b, o));
        SetOrNeed("Buffs.StatusEffects", buffs, "list of active effects", "have a buff on you, such as an aura");
        CheckOrNeed(buffs.Count > 0, "names of active effects", "have a buff on you, such as an aura", [.. Names("StatusEffect")]);

        const string monsters = "stand near magic or rare monsters";
        var magic = Of("ObjectMagicProperties");
        var mods = ModLists(magic);
        SetOrNeed("ObjectMagicProperties.Mods", mods, "lists of monster modifiers", monsters);
        SetOrNeed("ObjectMagicProperties.Rarity", mods.Count == 0 ? [] : Each(magic, Math.Max(8, mods[0] - 0x30), mods[0], 4, 1, (b, o) => At<int>(b, o) is >= 0 and <= 4)
            .Where(o => magic.Any(m => Int(m + o) is 1 or 2 or 3)), "normal to unique on nearby monsters", monsters);

        // One byte, so only the difference between you and your enemies tells it apart.
        var enemies = _entities.Where(e => Metadata(e).StartsWith("Metadata/Monsters/", StringComparison.Ordinal)).Select(e => Components(e).GetValueOrDefault("Positioned")).Where(c => c != 0).Take(100).ToList();
        var self = Components(_player).GetValueOrDefault("Positioned");
        Unsure("Positioned.Reaction", self == 0 || enemies.Count < 3 ? [] : Each(enemies, 0x100, 0x400, 1, 0.7, (b, o) => b[o] != 0 && (b[o] & 0x7F) != 1)
            .Where(o => (Byte(self + o) & 0x7F) == 1), "friend or enemy of nearby monsters", "stand near a few monsters");

        // The same place as Render, but as whole grid cells. Moving things differ for a moment, so not all have to agree.
        var placed = _entities.Select(Components).Where(c => c.ContainsKey("Positioned") && c.ContainsKey("Render")).Take(200)
            .Select(c => (At: c["Positioned"], X: Float(c["Render"] + Poe2.Render.CurrentWorldPosition) / Poe2.WorldToGridRatio, Y: Float(c["Render"] + Poe2.Render.CurrentWorldPosition + 4) / Poe2.WorldToGridRatio))
            .Where(p => p.X > 1f && p.Y > 1f).ToList();
        SetOrNeed("Positioned.GridPosition", placed.Count < 5 || !IsUsable("Render.CurrentWorldPosition") ? [] : Scan(0x100, 0x800, 4, o =>
            placed.Count(p => Math.Abs(Int(p.At + o) - p.X) <= 1.5f && Math.Abs(Int(p.At + o + 4) - p.Y) <= 1.5f) >= placed.Count * 0.7),
            "same place as the drawn position", "stand near some objects");

        // Half the size of the model: the same to both sides, and the middle of what stands on the ground is that far above it.
        var models = _entities.Select(Components).Where(c => c.ContainsKey("Render")).Take(200).Select(c => c["Render"])
            .Where(c => Float(c + Poe2.Render.CurrentWorldPosition + 8) is var z && float.IsFinite(z) && z != 0f).ToList();
        SetOrNeed("Render.ModelBounds", models.Count < 5 || !IsUsable("Render.CurrentWorldPosition") || !IsUsable("Render.TerrainHeight") ? [] : Scan(0x100, 0x300, 4, o =>
            models.Count(c => Float(c + o) is > 1f and < 1000f && Float(c + o) == Float(c + o + 4)
                && Math.Abs(Float(c + Poe2.Render.TerrainHeight) - Float(c + Poe2.Render.CurrentWorldPosition + 8) - Float(c + o + 8)) < 8f) >= models.Count * 0.5),
            "size of the models around you", "stand near some objects");

        var chests = Of("Chest");
        Unsure("ChestComponent.OpenState", Each(chests, 0x20, 0x300, 1, 1, (b, o) => b[o] <= 1).Where(o => chests.Any(c => Byte(c + o) == 1) && chests.Any(c => Byte(c + o) == 0)),
            "opened and closed chests differ", "stand near an opened and a closed chest", takeMoved: false);
        var doors = Of("TriggerableBlockage");
        Unsure("TriggerableBlockage.IsBlocked", Each(doors, 0x10, 0x80, 1, 1, (b, o) => b[o] <= 1).Where(o => doors.Any(c => Byte(c + o) == 1) && doors.Any(c => Byte(c + o) == 0)),
            "opened and closed doors differ", "stand near an opened and a closed door", takeMoved: false);
        SetOrNeed("WorldItemComponent.ItemEntity", Each(Of("WorldItem"), 0x10, 0x100, 8, 0.95, (b, o) => Metadata((nint)At<long>(b, o)).StartsWith("Metadata/Items", StringComparison.Ordinal)),
            "item lying on the ground", "drop an item on the ground");

        var machines = Of("StateMachine");
        var states = Each(machines, 0x40, 0x300, 8, 0.6, (b, o) => IsStateName(Ptr((nint)At<long>(b, o) + Poe2.StateMachine.StatesTable)));
        SetOrNeed("StateMachine.StatesPtr", states, "names of object states", "stand near some objects");
        if (states.Count > 0) Set("StateMachine.StatesValues", [states[0] + 8], "values right after the state names", machines.All(m => VectorCount(m + states[0] + 8, 8) is >= 0 and <= 256));
        else Needs("stand near some objects", "StateMachine.StatesValues");
        var several = machines.Where(m => states.Count > 0 && VectorCount(m + states[0] + 8, 8) >= 2).ToList();
        CheckOrNeed(several.Any(m => IsStateName(Ptr(Ptr(m + states[0]) + Poe2.StateMachine.StatesTable) + Poe2.StateMachine.StateStructSize)), "names of object states",
            "stand near some objects", "StateMachine.StatesTable", "StateMachine.StateStructSize");
        CheckOrNeed(machines.Count > 0 && machines.All(m => VectorCount(m + Poe2.StateMachine.ListenerVec, 8) is >= 0 and <= 256 && Byte(m + Poe2.StateMachine.Used) <= 1),
            "plausible on nearby objects", "stand near some objects", "StateMachine.ListenerVec", "StateMachine.Used");
    }

    private bool IsStateName(nint at) => at != 0 && reader.ReadStdString(at, 64) is { Length: >= 3 } s && s.All(c => c is '_' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9');

    private bool IsBuffList(byte[] b, int o)
    {
        var (first, last) = ((nint)At<long>(b, o), (nint)At<long>(b, o + 8));
        if (!IsHeap(first) || last <= first || (last - first) % 8 != 0 || last - first > 512 * 8) return false;
        return Identifier.IsMatch(Text(Ptr(Ptr(Ptr(first) + Poe2.StatusEffect.BuffDefinition) + Poe2.StatusEffect.BuffDefinitionName)));
    }

    /// <summary>A runecraft monolith's own data hangs behind one of the listeners of its state machine.</summary>
    private void FindMonolith()
    {
        const string need = "stand near a runecraft monolith";
        string[] fields = [.. Names("RuneStation")];
        if (IsUsable("StateMachine.StatesPtr"))
            foreach (var entity in _entities)
            {
                if (!Components(entity).TryGetValue("StateMachine", out var machine) || machine == 0) continue;
                var sockets = new Poe2Live(reader, _slot).ReadStateMachineStates(machine, out _).FirstOrDefault(s => s.Name == "sockets").Value;
                if (sockets is < 1 or > 16) continue;
                foreach (var (_, node) in Pointers(Ptr(machine + Poe2.StateMachine.ListenerVec), 0, (int)Math.Clamp(VectorCount(machine + Poe2.StateMachine.ListenerVec, 8), 0, 256) * 8))
                {
                    var listener = Ptr(node);
                    if (listener == 0) continue;
                    var back = Scan(0x40, 0x200, 8, o => Ptr(listener - o + Poe2.RuneStation.Owner) == entity);
                    if (back.Count == 0) continue;
                    var station = listener - back[0];
                    var holes = Scan(0x20, 0x80, 4, o => Int(station + o) == sockets);
                    if (holes.Count == 0) continue;
                    Set("RuneStation.ListenerSub", back, "leads to the monolith's own data");
                    Set("RuneStation.HoleCount", holes, $"{sockets} sockets");
                    Derive("RuneStation.PanelOpenListener", "RuneStation.ListenerSub");
                    foreach (var f in new[] { "AnchorRef", "AnchorHolder", "AnchorPos", "SelectedRecipe" }) Derive($"RuneStation.{f}", "RuneStation.HoleCount");
                    Check(true, "the monolith was read with it", "RuneStation.Owner");
                    var rune = Ptr(station + Poe2.RuneStation.AnchorRef) - Ptr(Ptr(Ptr(station + Poe2.RuneStation.AnchorHolder) + Poe2.RuneStation.AnchorTable));
                    CheckOrNeed(rune >= 0 && rune % Poe2.RuneStation.RuneStride == 0 && rune / Poe2.RuneStation.RuneStride < Poe2.RuneStation.RuneCount, "rune of the monolith", need,
                        "RuneStation.AnchorTable", "RuneStation.RuneStride");
                    return;
                }
            }
        Needs(need, fields);
    }

    private void FindExpedition()
    {
        const string need = "stand at an expedition you have not blown up yet";
        string[] fields = [.. Names("ExpeditionController")];
        var server = Ptr(_area + Poe2.AreaInstance.ServerDataPtr);
        if (_entities.Any(e => Metadata(e).Contains("ExpeditionDetonator", StringComparison.Ordinal)))
        {
            var hits = Pointers(server, 0x1800, 0x3400).Where(p => Poe2Live.TryParseExpeditionController(
                Int(p.Value + Poe2.ExpeditionController.TotalExplosives), Ptr(p.Value + Poe2.ExpeditionController.PlacedExplosives),
                Ptr(p.Value + Poe2.ExpeditionController.PlacedExplosives + 8), out var total, out _) && total >= 3).Select(p => p.Offset);
            Unsure("ExpeditionController.ServerDataPointer", hits, "number of explosives", need);
            CheckOrNeed(IsUsable("ExpeditionController.ServerDataPointer"), "number of explosives", need, "ExpeditionController.PlacedExplosives", "ExpeditionController.TotalExplosives");
        }
        Needs(need, fields);
    }

    /// <summary>What the mouse points at is two objects deep and empty most of the time, so all three parts are searched together.</summary>
    private void FindMouseOver()
    {
        string[] fields = ["InGameState.MouseOverHostPtr", "MouseOver.HostSubPtr", "MouseOver.SubEntityPtr"];
        var known = _entities.ToHashSet();
        var hits = new List<(int Host, int Sub, int Entity)>();
        foreach (var (host, hostObject) in Pointers(_inGameState, 0x200, 0x500))
            foreach (var (sub, subObject) in Pointers(hostObject, 0x300, 0x500))
                foreach (var (at, entity) in Pointers(subObject, 0x40, 0x120))
                    if (known.Contains(entity) && CanBePointedAt(Metadata(entity))) hits.Add((host, sub, at));
        var pick = hits.Contains((_builtIn[fields[0]], _builtIn[fields[1]], _builtIn[fields[2]]))
            ? (_builtIn[fields[0]], _builtIn[fields[1]], _builtIn[fields[2]])
            : hits.Count == 1 ? hits[0] : default((int Host, int Sub, int Entity)?);
        if (pick is { } p)
        {
            Set(fields[0], [p.Host], "leads to what the mouse points at", certain: false);
            Set(fields[1], [p.Sub], "leads to what the mouse points at", certain: false);
            Set(fields[2], [p.Entity], "what the mouse points at", certain: false);
        }
        Needs("point at a monster, item or NPC during the scan", fields);
    }

    /// <summary>Only what the user is asked to point at: the game always keeps a pointer to the map device in a similar place.</summary>
    internal static bool CanBePointedAt(string metadata)
        => metadata.StartsWith("Metadata/Monsters/", StringComparison.Ordinal) || metadata.StartsWith("Metadata/NPC/", StringComparison.Ordinal)
            || metadata.Contains("WorldItem", StringComparison.Ordinal);

    // ── windows ─────────────────────────────────────────────────────────────

    private void FindWindows(nint root)
    {
        Derive("UiElement.PositionModifier", "UiElement.RelativePos");
        Derive("UiElement.UiPositionModifier", "UiElement.RelativePos");
        Derive("UiElement.UiScaleIndex", "UiElement.Flags");
        Derive("AtlasNode.BadgeId", "UiElement.Flags");

        var windows = Children(root, 1000).ToList();
        var items = _items.ToHashSet();
        var tiles = new Dictionary<int, int>();
        var tileWindows = new Dictionary<int, HashSet<int>>();
        var labels = new List<Dictionary<int, string>>();
        var queue = new Queue<(nint Element, int Window)>(windows.Select((w, i) => (w, i)));
        for (var count = 0; count < 25000 && queue.TryDequeue(out var next); count++)
        {
            if (!IsElement(next.Element)) continue;
            foreach (var child in Children(next.Element, 2000)) queue.Enqueue((child, next.Window));
            var block = Block(next.Element, 0x800);
            var label = new Dictionary<int, string>();
            for (var o = 0x280; o + 0x20 <= block.Length; o += 8)
            {
                if (items.Contains((nint)At<long>(block, o)))
                {
                    tiles[o] = tiles.GetValueOrDefault(o) + 1;
                    (tileWindows.TryGetValue(o, out var set) ? set : tileWindows[o] = []).Add(next.Window);
                }
                var (length, capacity) = (At<long>(block, o + 0x10), At<long>(block, o + 0x18));
                if (length is >= 2 and <= 200 && capacity >= 7 && capacity >= length && capacity <= 4096 && WideString(next.Element + o) is { Length: > 1 } text)
                    label[o] = text;
            }
            if (label.Count > 1) labels.Add(label);
        }

        // Labels keep their text several times; the font names beside it are always the same few.
        var text0 = labels.SelectMany(l => l).GroupBy(t => t.Key).Where(g => g.Select(t => t.Value).Distinct().Count() >= 50)
            .Select(g => g.Key).Order().Take(1).ToList();
        Set("UiElement.Text", text0, "text of labels");
        if (text0.Count > 0)
            Set("Sekhema.ResourceText", labels.Where(l => l.ContainsKey(text0[0])).SelectMany(l => l.Where(t => t.Key > text0[0] && t.Value == l[text0[0]]))
                .GroupBy(t => t.Key).Where(g => g.Select(t => t.Value).Distinct().Count() >= 50).Select(g => g.Key).Order().Take(1), "second copy of the text of labels");
        SetOrNeed("RitualUi.TileItemEntity", tiles.Where(t => t.Value >= 5).OrderByDescending(t => t.Value).Select(t => t.Key).Take(1), "your items in the inventory window", "carry a few items");

        // Windows whose design size is unique.
        int WindowOfSize(float w, float h) => windows.FindIndex(e => IsElement(e) && Math.Abs(Float(e + Poe2.UiElement.SizeW) - w) < 1 && Math.Abs(Float(e + Poe2.UiElement.SizeH) - h) < 1);
        var sekhema = WindowOfSize(2260, 1273);
        if (sekhema >= 0)
        {
            Set("Sekhema.GameUiPanelChild", [sekhema], "window of the trial map's size");
            Set("UiRootStruct.SekhemaMapPtr", Scan(0x300, 0x1000, 8, o => Ptr(root + o) == windows[sekhema]), "leads to the trial map window");
            FindSekhemaFloor(windows[sekhema]);
        }
        var ritual = WindowOfSize(1385, 1272);
        if (ritual >= 0)
        {
            Set("UiRootStruct.RitualWindowChild", [ritual], "window of the ritual rewards' size");
            var grid = Children(windows[ritual], 100).ToList();
            SetOrNeed("UiRootStruct.RitualGridChild", Enumerable.Range(0, grid.Count).Where(i => Children(grid[i], 32).Any(t =>
                Metadata(Ptr(t + Poe2.RitualUi.TileItemEntity)).StartsWith("Metadata/Items", StringComparison.Ordinal))), "grid with reward items", "open the ritual reward window");
        }

        const string side = "open your stash or a vendor, and your inventory";
        var open = !IsUsable("RitualUi.TileItemEntity") ? [] : Scan(0x300, 0x1000, 8, o =>
            Ptr(root + o) is var p && p != 0 && tileWindows[Poe2.RitualUi.TileItemEntity].Any(i => windows[i] == p));
        // The window list further down always holds them; the two "open on this side" fields are empty while closed.
        var right = open.Where(o => o < Poe2.ImportantUi.MapParentPtr).ToList();
        // Several fields lead to the inventory. Only this one has the window open on the other side right before it.
        if (!right.Contains(_builtIn["UiRootStruct.RightPanelPtr"]))
            right = right.Where(o => Ptr(root + o - 8) is var left && left != Ptr(root + o)
                && tileWindows[Poe2.RitualUi.TileItemEntity].Any(i => windows[i] == left) && IsShown(left) && IsShown(Ptr(root + o))).ToList();
        Unsure("UiRootStruct.RightPanelPtr", right, "leads to the open inventory", side);
        if (IsUsable("UiRootStruct.RightPanelPtr")) Derive("UiRootStruct.LeftPanelPtr", "UiRootStruct.RightPanelPtr");
        Needs(side, "UiRootStruct.LeftPanelPtr");
        Needs("not used by the current game; the overlay finds the UI without it", "UiRootStruct.UiRootPtr", "UiRootStruct.GameUiPtr", "UiRootStruct.GameUiControllerPtr");
    }

    private void FindSekhemaFloor(nint window)
    {
        const string need = "open the map of a Trial of the Sekhemas";
        string[] layout = ["Sekhema.FloorLayers", "Sekhema.LayerStride", "Sekhema.RoomStride"];
        string[] rest = ["Sekhema.FloorClassifications", "Sekhema.FloorChoices", "Sekhema.FloorCounter", "Sekhema.ClassificationStride", "Sekhema.FloorObjectVariantFlag"];
        var panel = Children(window, 100).FirstOrDefault();
        foreach (var (offset, floor) in panel == 0 ? [] : Pointers(panel, 0x300, 0x500))
        {
            var layers = Scan(0x100, 0x300, 8, o => IsFloor(floor + o));
            if (layers.Count == 0) continue;
            Set("Sekhema.PanelFloorObject", [offset], "holds the rooms of this floor");
            // The two places are tried in turn, so it is enough that one of them is right.
            var usual = layers.Contains(_builtIn["Sekhema.FloorDataAlternate"]) ? "Sekhema.FloorDataAlternate" : "Sekhema.FloorDataActive";
            Set(usual, layers, "rooms of this floor");
            Derive(usual.EndsWith("Active", StringComparison.Ordinal) ? "Sekhema.FloorDataAlternate" : "Sekhema.FloorDataActive", usual);
            Check(true, "rooms of this floor", [.. layout, .. rest]);
            return;
        }
        Needs(need, [.. layout, .. rest, "Sekhema.PanelFloorObject", "Sekhema.FloorDataActive", "Sekhema.FloorDataAlternate"]);

        bool IsFloor(nint at)
        {
            var count = VectorCount(at + Poe2.Sekhema.FloorLayers, Poe2.Sekhema.LayerStride);
            return count is >= 3 and <= 64 && Enumerable.Range(0, (int)count).All(i =>
                VectorCount(Ptr(at + Poe2.Sekhema.FloorLayers) + i * Poe2.Sekhema.LayerStride, Poe2.Sekhema.RoomStride) is >= 1 and <= 64);
        }
    }

    /// <summary>The world map window by the page in it that is shown and has hundreds of map nodes.</summary>
    private void FindAtlasPage(nint root)
    {
        if (root == 0) return;
        foreach (var o in Scan(0x300, 0x1000, 8, o => IsElement(Ptr(root + o)) && IsShown(Ptr(root + o))))
        {
            var groups = Children(Ptr(root + o), 4).ToList();
            for (var g = 0; g < groups.Count; g++)
            {
                if (!IsElement(groups[g]) || !IsShown(groups[g])) continue;
                var pages = Children(groups[g], 20).ToList();
                var atlas = pages.FindIndex(p => IsElement(p) && IsShown(p) && ChildCount(p) > 300);
                if (atlas < 0) continue;
                Set("UiRootStruct.WorldMapPanelPtr", [o], "window with the Atlas nodes");
                Set("UiRootStruct.WorldMapPagesChild", [g], "pages of that window");
                Set("UiRootStruct.WorldMapAtlasPage", [atlas], "page with the Atlas nodes");
                return;
            }
        }
    }

    /// <summary>Needs a battle selected on the world map, with the army window open.</summary>
    private void FindConquerors(nint root)
    {
        const string need = "open the world map and your Conquerors army";
        var map = root == 0 || !IsUsable("UiRootStruct.WorldMapPanelPtr") ? 0 : Ptr(root + Poe2.UiRootStruct.WorldMapPanelPtr);
        var missions = !IsElement(map) || !IsShown(map) ? 0 : Children(map, 128).FirstOrDefault(l => IsShown(l) && IsFormation(Path(l, 3, 1)));
        if (missions != 0)
        {
            Set("UiRootStruct.ArmyPanelPtr", Scan(0x300, 0x1000, 8, o => IsElement(Ptr(root + o)) && IsFormation(Path(Ptr(root + o), 0, 0, 1, 0, 0, 0, 1, 1, 1))), "window with the army's slots");
            var cards = Children(Path(missions, 3, 1), 8).Concat(IsUsable("UiRootStruct.ArmyPanelPtr") ? Children(Path(Ptr(root + Poe2.UiRootStruct.ArmyPanelPtr), 0, 0, 1, 0, 0, 0, 1, 1, 1), 8) : [])
                .Where(slot => ChildCount(slot) >= 2).Select(slot => Path(slot, 0)).ToList();
            bool IsTroop(nint row) => row != 0 && Text(Ptr(row)).Length > 2 && Text(Ptr(row + Poe2.Conquerors.TroopName)).Length > 2
                && Int(row + Poe2.Conquerors.TroopPower) is > 0 and <= 10_000;
            if (cards.Count > 0)
            {
                Set("Conquerors.PortraitTroop", Scan(0x200, 0x500, 8, o => cards.All(c => Ptr(c + o) is var r && r != 0
                    && Text(Ptr(r)) is { Length: > 2 } id && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '/') && Int(c + o + 0x10) is > 0 and <= 100_000)), "troops of your army");
                if (IsUsable("Conquerors.PortraitTroop"))
                {
                    Derive("Conquerors.PortraitCount", "Conquerors.PortraitTroop");
                    var rows = cards.Select(c => Ptr(c + Poe2.Conquerors.PortraitTroop)).ToList();
                    if (!rows.All(IsTroop))
                        Set("Conquerors.TroopName", Scan(8, 0x80, 1, o => rows.All(r => Text(Ptr(r + o)) is { Length: > 2 } n && n.All(ch => ch is >= ' ' and < (char)0x3000) && n != Text(Ptr(r)))).Take(1), "names of your troops", certain: false);
                    Check(rows.All(IsTroop), "names of your troops", "Conquerors.TroopName");
                    Check(rows.All(r => new[] { Poe2.Conquerors.TroopTags, Poe2.Conquerors.TroopProperties, Poe2.Conquerors.TroopResistances }.All(o =>
                        Long(r + o) is var n && (n == 0 || (n is > 0 and <= 32 && Text(Ptr(Ptr(Ptr(r + o + 8)))).Length > 2)))), "traits of your troops",
                        "Conquerors.TroopTags", "Conquerors.TroopProperties", "Conquerors.TroopResistances");
                    var units = rows.Select(r => (Unit: Ptr(r + Poe2.Conquerors.TroopUnit), Power: Int(r + Poe2.Conquerors.TroopPower))).ToList();
                    Check(units.All(u => u.Unit != 0 && Int(u.Unit + Poe2.Conquerors.UnitPower) == u.Power && Int(u.Unit + Poe2.Conquerors.UnitLife) > 0
                        && Int(u.Unit + Poe2.Conquerors.UnitDamage) > 0), "the unit has the same power", "Conquerors.TroopPower", "Conquerors.TroopUnit", "Conquerors.UnitPower", "Conquerors.UnitLife", "Conquerors.UnitDamage");
                    Check(units.All(u => Int(Ptr(u.Unit + Poe2.Conquerors.UnitMonster) + Poe2.Conquerors.MonsterAttackDuration) is >= 250 and <= 5000),
                        "attack times of your troops", "Conquerors.UnitMonster", "Conquerors.MonsterAttackDuration");
                }
            }
            var mission = Path(missions, 0);
            if (mission != 0 && IsShown(mission))
            {
                Set("Conquerors.SelectedMission", Scan(0x300, 0x600, 8, o => Text(Ptr(Ptr(mission + o))).StartsWith("Conquerors_", StringComparison.Ordinal)), "the selected battle");
                var row = IsUsable("Conquerors.SelectedMission") ? Ptr(mission + Poe2.Conquerors.SelectedMission) : 0;
                if (row != 0)
                    Check(Int(row + Poe2.Conquerors.MissionRows) == 2 && Int(row + Poe2.Conquerors.MissionColumns) is >= 2 and <= 4
                        && Text(Ptr(row + Poe2.Conquerors.MissionName)).Length > 2 && Int(row + Poe2.Conquerors.MissionRequiredPower) is >= 0 and <= 100_000,
                        "size and name of the selected battle", "Conquerors.MissionName", "Conquerors.MissionRequiresSiege", "Conquerors.MissionRequiredPower",
                        "Conquerors.MissionRows", "Conquerors.MissionColumns");
            }
        }
        // On the Atlas the battle is part of the map's details.
        bool HasBattle(nint details) => details != 0 && IsShown(details)
            && Children(details, 64).Any(p => IsShown(p) && Children(p, 8).Any(s => ChildCount(s) == 1 && IsFormation(Path(s, 0))));
        var places = missions == 0 ? [] : Children(map, 128).SelectMany((window, i) => !IsShown(window) || window == missions ? []
            : Children(window, 8).Select((page, j) => (Page: page, Window: i, Index: j))).Where(p => HasBattle(p.Page)).ToList();
        if (places.Count == 1)
        {
            Set("Conquerors.TooltipChild", [places[0].Window], "the battle in the map's details");
            Set("Conquerors.TooltipAtlasChild", [places[0].Index], "the battle in the map's details");
        }
        Needs("select a Conquerors battle on the Atlas", "Conquerors.TooltipChild", "Conquerors.TooltipAtlasChild");
        Needs("only used for finished battles; not checked", "Conquerors.TooltipMissionChild");
        Needs("select a Conquerors battle on an act map", [.. OffsetOverrides.Names.Where(n => n.StartsWith("Conquerors.Mission", StringComparison.Ordinal)), "Conquerors.SelectedMission"]);
        Needs(IsUsable("Conquerors.PortraitTroop") ? "your troops were found, but this part of their data was not" : need, [.. OffsetOverrides.Names.Where(n => n.StartsWith("Conquerors.", StringComparison.Ordinal)), "UiRootStruct.ArmyPanelPtr"]);

        bool IsFormation(nint grid) => IsElement(grid) && ChildCount(grid) is 4 or 6 or 8;
        nint Path(nint element, params int[] path)
        {
            foreach (var index in path) element = element == 0 ? 0 : Children(element, 256).ElementAtOrDefault(index);
            return element;
        }
        string Text(nint at) => at == 0 ? "" : reader.ReadStringUtf16(at, 96).TrimEnd('\0');
        long Long(nint at) => reader.TryReadStruct<long>(at, out var v) ? v : -1;
    }

    private void FindAtlasContent(List<nint> nodes)
    {
        byte[] Vector(byte[] b, int o)
        {
            var (first, length) = ((nint)At<long>(b, o), At<long>(b, o + 8) - At<long>(b, o));
            return IsHeap(first) && length is > 0 and <= 1024 ? Block(first, (int)length) : [];
        }
        var sample = nodes.Select(n => Block(n, 0x480)).Where(b => b.Length > 0).ToList();
        int[] stats = [Poe2.GameStatIds.MapHasPowerfulBoss, Poe2.GameStatIds.MapGivesAtlasPoint, Poe2.GameStatIds.MapNodeHasAbyss, Poe2.GameStatIds.MapNodeHasIncursion];
        SetOrNeed("AtlasNode.StatVec", Scan(0x280, 0x470, 8, o => sample.Count(b => Vector(b, o) is { Length: >= 8 } v && v.Length % 8 == 0
            && Enumerable.Range(0, v.Length / 8).Any(i => stats.Contains(At<int>(v, i * 8)))) >= 10).Take(1), "stats of the maps", "open the Atlas map and carry a magic or rare item");
        // The rows of the content table that each map has; a second list with the same rows follows it.
        if (IsUsable("AtlasNode.StatVec"))
            Set("AtlasNode.ContentVec", Scan(Poe2.AtlasNode.StatVec + 0x18, Poe2.AtlasNode.StatVec + 0x80, 8, o =>
                sample.Select(b => Vector(b, o)).Where(v => v.Length > 0).ToList() is { Count: >= 10 } lists
                && lists.All(v => v.Length < 32) && lists.Count(v => v.Contains((byte)0)) > lists.Count / 3).Take(1), "content of the maps");
        Set("AtlasNode.WorldArea", Scan(0x280, 0x470, 8, o => nodes.Take(200).All(n => MapCode(Ptr(n + Poe2.AtlasNode.MapNodeId)) is { Length: > 0 } code
            && Text(Ptr(Ptr(n + o))) == code && IsLabel(Text(Ptr(Ptr(n + o) + Poe2.AtlasRow.AreaName))))).Take(1), "map code and map name");
        Check(IsUsable("AtlasNode.WorldArea"), "map name", "AtlasRow.AreaName");

        var row = nodes.Select(n => Ptr(Ptr(n + Poe2.AtlasNode.Content) + Poe2.AtlasRow.Headline)).FirstOrDefault(r => r != 0);
        bool IsContent(nint r) => Text(Ptr(r)) is { Length: >= 3 } id && id.All(char.IsAsciiLetterOrDigit) && Text(Ptr(r + Poe2.AtlasRow.HeadlineName)).Length > 2;
        Set("AtlasRow.ContentStride", row == 0 ? [] : Scan(0x38, 0x100, 1, s => Enumerable.Range(1, 6).All(i => IsContent(row + i * s))).Take(1), "rows of the content table");
        Check(IsUsable("AtlasRow.ContentStride"), "rows of the content table", "AtlasRow.ContentId");
    }

    private void FindAtlasDetails(nint root, nint canvas, List<nint> nodes)
    {
        Check(IsUsable("AtlasGraph.ConnectionsVec"), "links between nodes", "AtlasGraph.EdgeStride", "AtlasGraph.EdgeSourceOff", "AtlasGraph.EdgeTargetOff");
        Check(IsUsable("AtlasNode.DataMapId"), "map code inside the node data", "AtlasNode.DataStorage", "AtlasNode.DataModel");
        Needs("not used by the current game", "AtlasGraph.CurrentMarkerNodePtr");

        var content = nodes.Select(n => Ptr(n + Poe2.AtlasNode.Content)).Where(c => c != 0).Distinct().Take(400).ToList();
        var headline = Each(content, 0, 0x100, 1, 0.2, (b, o) => IsLabel(Text(Ptr((nint)At<long>(b, o) + Poe2.AtlasRow.HeadlineName))));
        Set("AtlasRow.Headline", headline, "name of the node's content");
        Check(headline.Count > 0, "name of the node's content", "AtlasRow.HeadlineName");
        FindAtlasContent(nodes);
        var categories = nodes.Select(n => Int(Ptr(n + Poe2.AtlasNode.MapNodeId) + Poe2.AtlasRow.MapCategory)).ToList();
        Check(categories.All(c => c is >= 0 and < 100) && categories.Any(c => c != 0) && categories.Count(c => c == 0) > nodes.Count / 2, "0 on ordinary maps", "AtlasRow.MapCategory");

        var others = Children(canvas, 20000).Where(IsElement).Except(nodes).ToList();
        string Reveal(nint e, int o) => Text(Ptr(Ptr(e + o))) is var s && s.EndsWith("_Reveal", StringComparison.Ordinal) ? s : "";
        var buttons = Scan(0x280, 0x400, 8, o => others.Any(e => Reveal(e, o).Length > 0));
        SetOrNeed("AtlasGraph.RegionButtonRowPtr", buttons, "name of a region button", "open an Atlas with towers still to reveal");
        if (buttons.Count > 0)
        {
            Derive("AtlasGraph.RegionButtonGrid", "AtlasGraph.RegionButtonRowPtr");
            Derive("AtlasGraph.RegionButtonRowIndex", "AtlasGraph.RegionButtonRowPtr");
        }
        Needs("open an Atlas with towers still to reveal", "AtlasGraph.RegionButtonGrid", "AtlasGraph.RegionButtonRowIndex");

        Needs("not used by the overlay any more", "AtlasPanel.UiRootChildIndex", "AtlasPanel.ExpectedChildCount");
        Check(VectorCount(canvas + Poe2.AtlasGraph.RitualCandTableBegin, Poe2.AtlasGraph.RitualCandEntryStride) > 100, "one entry per node", "AtlasGraph.RitualCandEntryStride");
    }


    // ── recording ───────────────────────────────────────────────────────────

    /// <summary>The value was not searched for, but what was read with it is right.</summary>
    private void Check(bool works, string evidence, params string[] names)
    {
        foreach (var name in names)
            if (works && !_found.ContainsKey(name)) _found[name] = new(name, _builtIn[name], _builtIn[name], FindState.Found, $"checked: {evidence}");
    }

    private void CheckOrNeed(bool works, string evidence, string scene, params string[] names)
    {
        Check(works, evidence, names);
        Needs(scene, names);
    }

    /// <summary>What has to be on screen or nearby to find the ones that are still missing.</summary>
    private void Needs(string scene, params string[] names)
    {
        foreach (var name in names)
            if (!_found.ContainsKey(name)) _found[name] = new(name, _builtIn[name], _builtIn[name], FindState.NeedsScene, scene);
    }

    private void SetOrNeed(string name, IEnumerable<int> hits, string evidence, string scene)
    {
        Set(name, hits, evidence);
        Needs(scene, name);
    }

    private bool IsShown(nint element) => element != 0 && (Int(element + Poe2.UiElement.Flags) & (1 << Poe2.UiElement.FlagVisibleBit)) != 0;

    /// <summary>
    /// For signatures that also match by chance: only the usual place or a single hit counts. With <paramref name="takeMoved"/>
    /// = false a single hit somewhere else does not count either, because other fields look just the same.
    /// </summary>
    private void Unsure(string name, IEnumerable<int> hits, string evidence, string scene, bool takeMoved = true)
    {
        var list = hits.ToList();
        if (Choose(list, _builtIn[name], takeMoved) is { } value) Set(name, [value], evidence, certain: value == _builtIn[name] && list.Count == 1);
        Needs(scene, name);
    }

    internal static int? Choose(IReadOnlyList<int> hits, int usual, bool takeMoved)
        => hits.Contains(usual) ? usual : takeMoved && hits.Count == 1 ? hits[0] : null;

    private static IEnumerable<string> Names(string type) => OffsetOverrides.Names.Where(n => n.StartsWith(type + ".", StringComparison.Ordinal));

    // ── memory ──────────────────────────────────────────────────────────────

    /// <summary>Offsets that pass on at least <paramref name="share"/> of the objects.</summary>
    private List<int> Each(IReadOnlyList<nint> objects, int from, int to, int step, double share, Func<byte[], int, bool> test)
    {
        var blocks = objects.Take(150).Select(o => Block(o, to + 0x10)).Where(b => b.Length > 0).ToList();
        if (blocks.Count == 0) return [];
        var needed = Math.Max(1, blocks.Count * share);
        return Scan(from, to, step, o =>
        {
            var (good, left) = (0, blocks.Count);
            foreach (var b in blocks)
            {
                if (test(b, o)) good++;
                if (good >= needed) return true;
                if (good + --left < needed) return false;
            }
            return false;
        });
    }

    /// <summary>Number of elements of a std::vector, -1 when it is not one.</summary>
    private long VectorCount(nint at, int stride)
    {
        if (at == 0 || !reader.TryReadStruct<StdVector>(at, out var v)) return -1;
        if (v.First == 0 && v.Last == 0) return 0;
        return !IsHeap(v.First) || v.Last < v.First || v.End < v.Last || (v.Last - v.First) % stride != 0 ? -1 : (v.Last - v.First) / stride;
    }

    private int Byte(nint at) => reader.TryReadStruct<byte>(at, out var v) ? v : -1;

    private static bool IsLabel(string s) => s.Length >= 3 && char.IsLetter(s[0]) && !s.Contains('/') && !s.Contains('_') && s.Any(char.IsLower);
}
