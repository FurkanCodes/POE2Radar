namespace POE2Radar.Core.Game;

/// <summary>
/// Ids of the game's stats: the row in its stats table + 1. A patch that adds stats moves every id after them,
/// so check all of these after each patch. Quick test: <see cref="MaximumLife"/> in the player's Stats component
/// must equal the maximum of the Life component.
/// </summary>
public static class GameStatIds
{
    // ✓ 2026-12-23, read on a live character: each was one lower before.
    public const int Armour = 236;
    public const int MaximumLife = 240;
    public const int MaximumEnergyShield = 242;
    public const int EvasionRating = 277;

    // 2026-12-23: from the same stat list as the ones above, not seen in the game yet.
    public const int MovementSpeedOnlyFromEvasion = 9337; // Queen of the Forest; was 9490
    public const int ExpeditionExplosionRadiusPercent = 13234; // was 13471
    public const int ExpeditionPlacementDistancePercent = 13448; // was 13685
    public const int RitualRiteAdditionalMaps = 26245; // was 26379
    public const int RitualRiteSecondModChancePercent = 26246; // was 26380
}
