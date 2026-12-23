using System.Numerics;
using POE2Radar.Core.Game;
using POE2Radar.Core.Pathfinding;
using POE2Radar.Overlay.Config;
using POE2Radar.Overlay.Web;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using GameVector2 = POE2Radar.Core.Game.Vector2;

namespace POE2Radar.Overlay.Tests;

public sealed class RadarLookTests
{
    private static DisplayRule Rule(string name, string color, int col, int row)
        => new() { Name = name, Color = color, Sprite = SpriteIconRef.Cell(col, row, 1.25f) };

    [Fact]
    public void Apply_GivesMagicMonstersTheirOwnIconAndColors()
    {
        var magic = Rule("Monster · Magic", "#73A6FF", 4, 57);
        var rare = Rule("Monster · Rare", "#FFD926", 4, 57);

        Assert.True(RadarLook.Apply([magic, rare]));

        Assert.Equal(("#FFFFFF", 6, 3), (magic.Color, magic.Sprite!.Col, magic.Sprite.Row));
        Assert.Equal(("#FFFFFF", 4, 57), (rare.Color, rare.Sprite!.Col, rare.Sprite.Row));
        Assert.False(RadarLook.Apply([magic, rare]));
    }

    [Fact]
    public void Apply_KeepsColorsAndIconsPickedByTheUser()
    {
        var recolored = Rule("Monster · Rare", "#12AB34", 4, 57);
        var newIcon = Rule("Waypoint", "#12AB34", 9, 9);
        var unknown = Rule("My rule", "#FFD926", 4, 57);

        Assert.False(RadarLook.Apply([recolored, newIcon, unknown]));

        Assert.Equal("#12AB34", recolored.Color);
        Assert.Equal((9, 9), (newIcon.Sprite!.Col, newIcon.Sprite.Row));
        Assert.Equal("#FFD926", unknown.Color);
    }

    [Fact]
    public void Apply_ReplacesOnlyTheOldDefaultTerrainColor()
    {
        var old = new RadarSettings { ShowTerrain = false, Terrain = new() { EdgeColor = "#FF0000" } };
        var own = new RadarSettings { ShowTerrain = false, Terrain = new() { EdgeColor = "#1ECE3E" } };

        RadarLook.Apply(old);
        RadarLook.Apply(own);

        Assert.True(old.ShowTerrain);
        Assert.Equal(TerrainSettings.DefaultEdgeColor, old.Terrain.EdgeColor);
        Assert.False(own.ShowTerrain);
        Assert.Equal("#1ECE3E", own.Terrain.EdgeColor);
    }

    [Fact]
    public void Greyscale_LetsATintReachFullStrength()
    {
        using var sheet = new Image<Rgba32>(64, 64);
        sheet[1, 1] = new Rgba32(180, 20, 20, 255);
        sheet[2, 2] = new Rgba32(90, 10, 10, 128);

        IconAtlas.ToGreyscale(sheet);

        Assert.Equal(new Rgba32(255, 255, 255, 255), sheet[1, 1]);
        Assert.Equal(new Rgba32(127, 127, 127, 128), sheet[2, 2]);
    }

    private static Poe2Live.TerrainData Room(int baseHeight)
    {
        var cells = new byte[69 * 69];
        for (var y = 30; y <= 40; y++)
        for (var x = 30; x <= 40; x++)
            cells[y * 69 + x] = 1;
        var tiles = Enumerable.Repeat(new TerrainHeights.TileRef(baseHeight, 0, null), 9).ToArray();
        return new Poe2Live.TerrainData(cells, 69, 69, new TerrainHeights(3, 3, tiles));
    }

    [Fact]
    public void Terrain_IsMovedToWhereTheGameDrawsThatHeight()
    {
        const int steps = 20;
        var terrain = Room(steps);
        var height = terrain.Heights!.At(30, 30);
        var shift = TerrainTextureCache.HeightShift(height);
        using var image = TerrainTextureCache.BuildImage(terrain, new TerrainSettings { EdgeThickness = 1f });

        Assert.True(image[30 - shift, 30 - shift].A > 0);
        Assert.Equal(0, image[35 - shift, 35 - shift].A);

        // The flat quad at height 0 must put the moved pixel where the cell itself belongs.
        var real = MapProjection.GridDeltaToMapDelta(new GameVector2 { X = 30, Y = 30 }, 1f, height);
        var drawn = MapProjection.GridDeltaToMapDelta(new GameVector2 { X = 30 - shift, Y = 30 - shift }, 1f);
        Assert.Equal(real.X, drawn.X, 3);
        Assert.InRange(MathF.Abs(real.Y - drawn.Y), 0f, 0.7f);
    }

    [Fact]
    public void Terrain_ThicknessAndFillChangeTheImage()
    {
        static int Visible(Image<Rgba32> image)
        {
            var count = 0;
            for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++)
                if (image[x, y].A > 0) count++;
            return count;
        }

        var terrain = Room(0);
        using var thin = TerrainTextureCache.BuildImage(terrain, new TerrainSettings { EdgeThickness = 1f });
        using var thick = TerrainTextureCache.BuildImage(terrain, new TerrainSettings { EdgeThickness = 4f });
        using var filled = TerrainTextureCache.BuildImage(terrain, new TerrainSettings { EdgeThickness = 1f, InteriorOpacity = 0.3f });

        Assert.Equal(40, Visible(thin));
        Assert.True(Visible(thick) > Visible(thin) * 2);
        Assert.Equal(121, Visible(filled));
        Assert.Equal(new Rgba32(0x50, 0x64, 0x82, 76), filled[35, 35]);
    }

    [Fact]
    public void PickingAColorMakesAnInvisibleFillVisible()
    {
        Assert.Equal(0.2f, TerrainSettings.VisibleOpacity(0f));
        Assert.Equal(0.7f, TerrainSettings.VisibleOpacity(0.7f));
    }
}
