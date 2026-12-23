namespace POE2Radar.Core.Game;

/// <summary>
/// Ground height of every grid cell in an area, in world units (negative is up). Each 23×23 tile has a base
/// height plus a shared, rotated height patch, so the whole area is kept as tiles instead of one large grid.
/// </summary>
public sealed class TerrainHeights
{
    private const int Tile = Poe2.Terrain.TileGridCells;
    private const int PatchCells = Tile * Tile;
    private const float UnitsPerStep = 7.8125f;

    // Tile rotation → how to read its patch: bit 0 mirrors X, bit 1 mirrors Y, bit 2 swaps the axes.
    // Found by matching heights across neighbouring tile edges (✓ agrees with live objects' ground height).
    private static readonly byte[] Orientation = [0, 5, 3, 6, 1, 7, 2, 4];

    private readonly int _tilesX;
    private readonly int _tilesY;
    private readonly TileRef[] _tiles;

    /// <summary>One tile: base height in steps, rotation 0–7, and its decoded patch (null when flat).</summary>
    public readonly record struct TileRef(int Base, byte Rotation, sbyte[]? Patch);

    public TerrainHeights(int tilesX, int tilesY, TileRef[] tiles)
    {
        if (tilesX <= 0 || tilesY <= 0 || tiles.Length < (long)tilesX * tilesY)
            throw new ArgumentException("Tile count does not match the area size.", nameof(tiles));
        (_tilesX, _tilesY, _tiles) = (tilesX, tilesY, tiles);
    }

    /// <summary>Height of one cell. Cells outside the area use the nearest edge cell.</summary>
    public float At(int x, int y)
    {
        x = Math.Clamp(x, 0, _tilesX * Tile - 1);
        y = Math.Clamp(y, 0, _tilesY * Tile - 1);
        var tile = _tiles[y / Tile * _tilesX + x / Tile];
        var steps = tile.Base;
        if (tile.Patch is { } patch)
        {
            var (px, py) = (x % Tile, y % Tile);
            var how = Orientation[tile.Rotation & 7];
            if ((how & 1) != 0) px = Tile - 1 - px;
            if ((how & 2) != 0) py = Tile - 1 - py;
            if ((how & 4) != 0) (px, py) = (py, px);
            steps += patch[py * Tile + px];
        }
        return -steps * UnitsPerStep;
    }

    /// <summary>Height between cells, blended so moving markers do not jump from step to step.</summary>
    public float At(System.Numerics.Vector2 grid)
    {
        if (!float.IsFinite(grid.X) || !float.IsFinite(grid.Y)) return 0f;
        var (x, y) = ((int)MathF.Floor(grid.X), (int)MathF.Floor(grid.Y));
        var (fx, fy) = (grid.X - x, grid.Y - y);
        var top = At(x, y) * (1 - fx) + At(x + 1, y) * fx;
        var bottom = At(x, y + 1) * (1 - fx) + At(x + 1, y + 1) * fx;
        return top * (1 - fy) + bottom * fy;
    }

    /// <summary>
    /// Unpack a height patch. The game stores 529 plain bytes, one byte for a flat patch, or a palette of
    /// 2, 4 or 16 heights followed by 1, 2 or 4 bits per cell. Returns null when the size is not one of these.
    /// </summary>
    public static sbyte[]? DecodePatch(ReadOnlySpan<byte> data)
    {
        var bits = data.Length switch { 1 => 0, 69 => 1, 137 => 2, 281 => 4, PatchCells => 8, _ => -1 };
        if (bits < 0) return null;

        var patch = new sbyte[PatchCells];
        if (bits == 0)
        {
            Array.Fill(patch, (sbyte)data[0]);
            return patch;
        }
        if (bits == 8)
        {
            for (var i = 0; i < PatchCells; i++) patch[i] = (sbyte)data[i];
            return patch;
        }

        var palette = 1 << bits;
        var perByte = 8 / bits;
        for (var i = 0; i < PatchCells; i++)
            patch[i] = (sbyte)data[(data[palette + i / perByte] >> (i % perByte * bits)) & (palette - 1)];
        return patch;
    }
}
