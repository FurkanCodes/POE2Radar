using NumVec2 = System.Numerics.Vector2;

namespace POE2Radar.Core.Game;

public sealed partial class Poe2Live
{
    private const long MapStatsEveryMs = 3000;
    private readonly Dictionary<uint, MapContentFinder> _contentByArea = new();
    private MapContentFinder _content = new();
    private long _nextMapStats;

    /// <summary>What the current map holds. Filled by <see cref="Entities"/>.</summary>
    public MapContentSummary MapContent => _content.Summary with { Supplies = _supplies.Places.Count };

    /// <summary>Kept after leaving an area, so a finished Breach stays off the map on return.</summary>
    private void StartMapContent(nint areaInstance)
    {
        _nextMapStats = 0;
        var hash = AreaHash(areaInstance);
        if (hash == 0) { _content = new(); return; }
        if (_contentByArea.TryGetValue(hash, out var known)) { known.Restart(); _content = known; return; }
        if (_contentByArea.Count >= MaxRememberedAreas) _contentByArea.Remove(_contentByArea.Keys.First());
        _content = _contentByArea[hash] = new();
    }

    private void UpdateMapContent(nint areaInstance, TerrainData? terrain, bool everythingRead)
    {
        if (Environment.TickCount64 >= _nextMapStats)
        {
            _nextMapStats = Environment.TickCount64 + MapStatsEveryMs;
            if (ReadStats(areaInstance + Poe2.AreaInstance.AreaStats) is { } stats) _content.ObserveStats(stats);
            if (!_content.TilesRead) _content.ReadTiles(ReadTiles(areaInstance));
        }
        if (everythingRead) _content.UpdateEstimates(terrain);
        if (Ptr(areaInstance + Poe2.AreaInstance.LocalPlayer) is var player && player != 0 && EntityWorld(player) is { } at)
            _content.PlayerAt(new(at.X / Poe2.WorldToGridRatio, at.Y / Poe2.WorldToGridRatio));
    }

    /// <summary>Every terrain tile of the area with the grid cell of its corner.</summary>
    private List<(string Path, NumVec2 Corner)> ReadTiles(nint areaInstance)
    {
        var tiles = new List<(string, NumVec2)>();
        var terrain = areaInstance + Poe2.AreaInstance.TerrainMetadata;
        if (!_reader.TryReadStruct<long>(terrain + Poe2.Terrain.TotalTiles, out var perRow) || perRow <= 0
            || !_reader.TryReadStruct<StdVector>(terrain + Poe2.Terrain.TileDetailsPtr, out var vec) || vec.First == 0) return tiles;
        var bytes = (long)vec.Last - (long)vec.First;
        if (bytes <= 0 || bytes > 1_000_000L * Poe2.TileStructureSize) return tiles;
        var raw = new byte[bytes];
        if (_reader.TryReadBytes(vec.First, raw) != raw.Length) return tiles;

        var paths = new Dictionary<nint, string>();
        for (var i = 0; (i + 1) * (long)Poe2.TileStructureSize <= bytes; i++)
        {
            var file = (nint)BitConverter.ToInt64(raw, i * Poe2.TileStructureSize + Poe2.TileStructure.TgtFilePtr);
            if (file == 0) continue;
            if (!paths.TryGetValue(file, out var path)) paths[file] = path = ReadStdWString(file + Poe2.TgtFileStruct.TgtPath) ?? "";
            if (path.Length > 0) tiles.Add((path, new NumVec2(i % perRow, i / perRow) * Poe2.Terrain.TileGridCells));
        }
        return tiles;
    }

    /// <summary>A Breach or pit that is not in memory now, as an entity: rules, icons and paths then work as usual.</summary>
    private static EntityDot ContentDot(MapContentFinder.Place place, TerrainData? terrain)
    {
        var height = GroundHeight(terrain, place.Grid);
        return new EntityDot(place.Id, 0, place.Grid,
            new Vector3 { X = place.Grid.X * Poe2.WorldToGridRatio, Y = place.Grid.Y * Poe2.WorldToGridRatio, Z = height },
            height, EntityCategory.Other, place.Path, 0, 0, true, 0, Rarity.NonMonster,
            Opened: false, IsSleeping: true, GameIcon: place.GameIcon);
    }
}
