namespace POE2Radar.Core.Game;

/// <summary>
/// Ids of the game's stats: the row in its stats table + 1. A patch that adds stats moves every id after them,
/// so check all of these after each patch. Quick test: <see cref="MaximumLife"/> in the player's Stats component
/// must equal the maximum of the Life component. That does not cover the larger ids: read those from the stats table
/// itself, which the game keeps in memory (rows of 0x6A bytes, each starting with a pointer to the stat's name).
/// </summary>
public static class GameStatIds
{
    // ✓ 2026-12-24, by name from the game's own stats table; unchanged.
    public const int Armour = 236;
    public const int MaximumLife = 240;
    public const int MaximumEnergyShield = 242;
    public const int EvasionRating = 277;

    // ✓ 2026-12-24, by name from the game's own stats table.
    public const int MovementSpeedOnlyFromEvasion = 9338; // Queen of the Forest; was 9337
    public const int ExpeditionExplosionRadiusPercent = 13235; // was 13234
    public const int ExpeditionPlacementDistancePercent = 13449; // was 13448
    public const int RitualRiteAdditionalMaps = 26249; // was 26245
    public const int RitualRiteSecondModChancePercent = 26250; // was 26246
}
