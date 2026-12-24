using POE2Radar.Core.Game;
using POE2Radar.Overlay.Farming;
using Xunit;

namespace POE2Radar.Overlay.Tests;

public sealed class FarmHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("farm-history-").FullName;
    private string PathOf => Path.Combine(_dir, "runs.jsonl");
    public void Dispose() => Directory.Delete(_dir, true);

    private static FarmRun Run(string id, string name, double minutes, double ex, params string[] content) => new()
    {
        Id = id, Hash = id, Name = name, Seconds = minutes * 60, ValueEx = ex, Content = content,
        StartedUtc = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void MapsStayAfterARestart_AndTheLastLineCounts()
    {
        var history = new FarmHistory(PathOf);
        history.Put(Run("a", "Crypt", 1, 5));
        history.Put(Run("a", "Crypt", 4, 20, "Breach"));
        history.Put(Run("b", "Bluff", 3, 1));
        history.Remove("b");

        var run = Assert.Single(new FarmHistory(PathOf).Runs());
        Assert.Equal((20d, 240d), (run.ValueEx, run.Seconds));
        Assert.Equal(["Breach"], run.Content);
    }

    [Fact]
    public void ALineCutOffByACrash_CostsOnlyThatLine()
    {
        new FarmHistory(PathOf).Put(Run("a", "Crypt", 4, 20));
        File.AppendAllText(PathOf, "{\"id\":\"b\",\"ha");

        new FarmHistory(PathOf).Put(Run("c", "Bluff", 4, 20));
        Assert.Equal(["a", "c"], new FarmHistory(PathOf).Runs().Select(r => r.Id).Order());
    }

    [Fact]
    public void ALongFileIsShortened_WithoutLosingMaps()
    {
        var history = new FarmHistory(PathOf);
        for (var i = 1; i <= 150; i++) history.Put(Run("a", "Crypt", i, i));
        Assert.Equal(150, Assert.Single(new FarmHistory(PathOf).Runs()).ValueEx);
        Assert.Single(File.ReadAllLines(PathOf));
    }

    [Fact]
    public void StartingOver_KeepsABackup()
    {
        var history = new FarmHistory(PathOf);
        history.Put(Run("a", "Crypt", 4, 20));
        history.Clear();
        Assert.Empty(history.Runs());
        Assert.Empty(new FarmHistory(PathOf).Runs());
        Assert.Single(Directory.GetFiles(_dir, "*.bak"));
    }

    [Fact]
    public void TheSameMapGoesOn_ButNotTheNextDay()
    {
        var history = new FarmHistory(PathOf);
        var run = Run("a", "Crypt", 4, 20);
        history.Put(run);
        Assert.Equal(run.Id, history.Unfinished("a", run.StartedUtc.AddHours(1))?.Id);
        Assert.Null(history.Unfinished("a", run.StartedUtc.AddHours(25)));
        Assert.Null(history.Unfinished("other", run.StartedUtc));
    }

    [Fact]
    public void ContentIsComparedWithMapsWithoutIt()
    {
        FarmRun[] runs = [Run("a", "Crypt", 10, 30, "Breach", "Ritual"), Run("b", "Crypt", 20, 30, "Breach"), Run("c", "Bluff", 10, 10)];

        var breach = FarmStats.ByContent(runs).Single(r => r.Name == "Breach");
        Assert.Equal((2, 900d, 30d, 120d), (breach.Runs, breach.SecondsPerRun, breach.ExPerRun, breach.ExPerHour));
        Assert.Equal(1d, breach.Difference!.Value, 6); // 120 against 60 an hour
        Assert.Equal(1, FarmStats.ByContent(runs).Single(r => r.Name == FarmStats.NoContent).Runs);
        Assert.Equal(2, FarmStats.ByMap(runs).Single(r => r.Name == "Crypt").Runs);
    }

    [Theory]
    [InlineData("MapCrypt", true)]
    [InlineData("ExpeditionLogBook_Reef", true)]
    [InlineData("MapHeadland", true)]
    [InlineData("G1_4", false)]
    [InlineData("C_G2_1", false)]
    [InlineData("P2_4", false)]
    [InlineData("G_Endgame_Town", false)]
    [InlineData("G1_town", false)]
    [InlineData("HideoutLimestone", false)]
    [InlineData("", false)]
    public void OnlyEndgameMapsCount(string code, bool counts) => Assert.Equal(counts, FarmStats.Counts(code));

    [Fact]
    public void OnlyWhatTheMapHoldsIsNamed()
        => Assert.Equal(["Abyss", "Corrupted"], FarmStats.ContentOf(new MapContentSummary(0, 0, true, false, false, false, false, Corrupted: true)));
}
