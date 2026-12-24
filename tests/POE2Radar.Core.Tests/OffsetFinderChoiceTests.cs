using POE2Radar.Research.OffsetFinder;
using Xunit;

namespace POE2Radar.Core.Tests;

public class OffsetFinderChoiceTests
{
    [Fact]
    public void AMovedValue_IsOnlyTakenWhenNothingElseLooksTheSame()
    {
        Assert.Equal(0x440, OffsetFinderEngine.Choose([0x290, 0x440, 0x700], 0x440, takeMoved: true));
        Assert.Equal(0x448, OffsetFinderEngine.Choose([0x448], 0x440, takeMoved: true));
        Assert.Null(OffsetFinderEngine.Choose([0x290, 0x448], 0x440, takeMoved: true));
        Assert.Null(OffsetFinderEngine.Choose([0x1C0], 0x168, takeMoved: false));
        Assert.Equal(0x168, OffsetFinderEngine.Choose([0x168, 0x1C0], 0x168, takeMoved: false));
    }

    [Theory]
    [InlineData("Metadata/Monsters/Zombies/Zombie@80", true)]
    [InlineData("Metadata/NPC/Four_Act1/Una", true)]
    [InlineData("Metadata/MiscellaneousObjects/WorldItem", true)]
    [InlineData("Metadata/MapDevices/PrisonerAltarMapDevice/PrisonAltarMapDevice", false)]
    public void OnlyWhatTheUserPointsAt_CountsAsMouseTarget(string metadata, bool expected)
        => Assert.Equal(expected, OffsetFinderEngine.CanBePointedAt(metadata));
}
