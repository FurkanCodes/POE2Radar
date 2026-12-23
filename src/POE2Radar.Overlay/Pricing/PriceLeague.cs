namespace POE2Radar.Overlay.Pricing;

/// <summary>Decides which league's prices to load.</summary>
public static class PriceLeague
{
    public const string Auto = "Auto";

    public static bool IsAuto(string? setting)
        => string.IsNullOrWhiteSpace(setting) || setting.Trim().Equals(Auto, StringComparison.OrdinalIgnoreCase);

    /// <summary>The league to load, or "" while the game's league is not known yet (never a guess: another
    /// league's prices are worse than none).</summary>
    public static string Resolve(string? setting, string? gameLeague, string lastGameLeague)
    {
        if (!IsAuto(setting)) return setting!.Trim();
        var league = ForTrading(gameLeague);
        return league.Length > 0 ? league : lastGameLeague;
    }

    /// <summary>Solo leagues have no market of their own: "HC SSF Name" is priced like "HC Name".</summary>
    public static string ForTrading(string? league)
        => string.Join(' ', (league ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !word.Equals("SSF", StringComparison.OrdinalIgnoreCase)));
}
