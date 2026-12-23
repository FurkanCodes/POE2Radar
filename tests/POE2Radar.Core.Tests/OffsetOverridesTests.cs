using POE2Radar.Core.Game;
using POE2Radar.Research.OffsetFinder;
using Xunit;

namespace POE2Radar.Core.Tests;

/// <summary>These change the shared offset table, so they must not run beside tests that read it.</summary>
[CollectionDefinition(nameof(OffsetTableCollection), DisableParallelization = true)]
public sealed class OffsetTableCollection;

[Collection(nameof(OffsetTableCollection))]
public sealed class OffsetOverridesTests : IDisposable
{
    private const string Build = "11112222-33334444";
    private readonly string _dir = Directory.CreateTempSubdirectory("poe2radar-offsets-").FullName;
    private string FilePath => Path.Combine(_dir, OffsetOverrides.FileName);

    public void Dispose()
    {
        OffsetOverrides.ResetToBuiltIn();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void SavedFileIsAppliedToTheSameGameBuild()
    {
        var builtInFlags = Poe2.UiElement.Flags;
        OffsetOverrides.Save(FilePath, new(Build, 0x1234, new() { ["InGameState.Camera"] = 0x444 }));

        var result = OffsetOverrides.Load(FilePath, Build);

        Assert.Equal(OffsetOverrides.LoadStatus.Applied, result.Status);
        Assert.Equal(0x444, Poe2.InGameState.Camera);
        Assert.Equal(builtInFlags, Poe2.UiElement.Flags);
        Assert.Equal(0x1234, OffsetOverrides.GameStateSlotRva);
    }

    [Fact]
    public void AliasesFollowTheOverriddenField()
    {
        OffsetOverrides.Set("InGameState.KeyboardUiRootStructPtr", 0x400);
        Assert.Equal(0x400, Poe2.InGameState.UiRoot);
    }

    [Theory]
    [InlineData("99999999-33334444")]
    [InlineData("")]
    public void FileForAnotherGameBuildIsIgnored(string running)
    {
        var builtIn = Poe2.InGameState.Camera;
        OffsetOverrides.Save(FilePath, new(Build, 0x1234, new() { ["InGameState.Camera"] = 0x444 }));

        Assert.Equal(OffsetOverrides.LoadStatus.DifferentGameBuild, OffsetOverrides.Load(FilePath, running).Status);
        Assert.Equal(builtIn, Poe2.InGameState.Camera);
        Assert.Equal(0, OffsetOverrides.GameStateSlotRva);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"gameBuild":"11112222-33334444","gameStateSlotRva":"0x10","offsets":{"InGameState.Camera":"0x444","No.Such":"0x1"}}""")]
    [InlineData("""{"gameBuild":"11112222-33334444","gameStateSlotRva":"0x10","offsets":{"InGameState.Camera":"0x99999"}}""")]
    [InlineData("""{"gameBuild":"11112222-33334444","gameStateSlotRva":"0x10","offsets":{"InGameState.Camera":1092}}""")]
    [InlineData("""{"gameBuild":"11112222-33334444","offsets":{"InGameState.Camera":"0x444"}}""")]
    public void DamagedFileChangesNothing(string json)
    {
        var before = OffsetOverrides.Snapshot();
        File.WriteAllText(FilePath, json);

        Assert.Equal(OffsetOverrides.LoadStatus.Invalid, OffsetOverrides.Load(FilePath, Build).Status);
        Assert.Equal(before, OffsetOverrides.Snapshot());
    }

    [Fact]
    public void RemovingTheFileRestoresTheBuiltInTable()
    {
        var builtIn = Poe2.InGameState.Camera;
        OffsetOverrides.Save(FilePath, new(Build, 0, new() { ["InGameState.Camera"] = 0x444 }));
        OffsetOverrides.Load(FilePath, Build);
        File.Delete(FilePath);

        Assert.Equal(OffsetOverrides.LoadStatus.NoFile, OffsetOverrides.Load(FilePath, Build).Status);
        Assert.Equal(builtIn, Poe2.InGameState.Camera);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "POE2Radar.slnx"))) dir = dir.Parent;
        return dir.FullName;
    }

    private static FindReport Report(params FoundOffset[] offsets) => new(Build, 0x1000, offsets, null);

    private static FoundOffset[] AllRequired()
        => [.. FindReport.Required.Select(n => new FoundOffset(n, 1, 1, FindState.Found, ""))];

    [Fact]
    public void IncompleteScanCannotBeSaved()
    {
        Assert.True(Report(AllRequired()).CanSave);
        Assert.False(Report(AllRequired()[1..]).CanSave);
        Assert.False((Report(AllRequired()) with { Error = "no zone" }).CanSave);
    }

    [Fact]
    public void ScanWithoutTheAtlasKeepsEarlierAtlasResult()
    {
        OffsetFinderApp.Save(Report([.. AllRequired(), new("AtlasNode.Biome", 1, 0x360, FindState.Found, "")]), FilePath);
        OffsetFinderApp.Save(Report([.. AllRequired(), new("AtlasNode.Biome", 1, 1, FindState.NeedsAtlas, "")]), FilePath);

        Assert.Equal(0x360, OffsetOverrides.Parse(File.ReadAllText(FilePath)).Offsets["AtlasNode.Biome"]);
    }

    /// <summary>Every overridable offset must be writable in the real source file, in the right class.</summary>
    [Fact]
    public void WriteSourceUpdatesEveryOffsetInTheRealFile()
    {
        var source = Path.Combine(RepoRoot(), "src", "POE2Radar.Core", "Game", "Poe2Offsets.cs");
        var copy = Path.Combine(_dir, "Poe2Offsets.cs");
        File.Copy(source, copy);
        var next = 0x700;
        var offsets = OffsetOverrides.Names.Select(n => new FoundOffset(n, OffsetOverrides.Get(n), next++, FindState.Found, "test")).ToArray();

        Assert.Equal(offsets.Length, OffsetFinderApp.WriteSource(Report(offsets), copy));

        var text = File.ReadAllText(copy);
        Assert.Contains($"ValidatedGameBuild = \"{Build}\"", text);
        foreach (var o in offsets)
        {
            var (type, field) = (o.Name.Split('.')[0], o.Name.Split('.')[1]);
            var body = text[text.IndexOf($"public static class {type}", StringComparison.Ordinal)..];
            body = body[..(body.IndexOf("public static class ", 20, StringComparison.Ordinal) is > 0 and var end ? end : body.Length)];
            Assert.Matches($@"public static int {field}\s*= 0x{o.Value:X3};", body);
        }
    }
}
