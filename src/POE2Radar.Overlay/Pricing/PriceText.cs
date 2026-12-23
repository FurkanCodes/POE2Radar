namespace POE2Radar.Overlay.Pricing;

/// <summary>Splits a price such as "1.25 div" into the number and the icon that stands for the currency.</summary>
internal static class PriceText
{
    private static readonly (string Unit, string Icon)[] Units =
    [
        (" div", "divine.png"),
        (" ex", "exalted.png"),
        (" chaos", "chaos.png"),
        (" c", "chaos.png"),
    ];

    public static bool TrySplit(string? text, out string amount, out string iconFile)
    {
        foreach (var (unit, icon) in Units)
        {
            if (text is null || !text.EndsWith(unit, StringComparison.Ordinal)) continue;
            amount = text[..^unit.Length];
            iconFile = icon;
            return amount.Length > 0 && char.IsDigit(amount[^1]);
        }

        amount = iconFile = "";
        return false;
    }
}
