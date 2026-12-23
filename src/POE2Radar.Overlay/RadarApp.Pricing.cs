using POE2Radar.Overlay.Pricing;

namespace POE2Radar.Overlay;

public sealed partial class RadarApp
{
    private static string PriceCacheDir => Path.Combine(AppContext.BaseDirectory, "PriceCache");

    private volatile string _gameLeague = "";

    /// <summary>The league every price feature uses: the one being played unless the user picked another.</summary>
    private string CurrentPriceLeague(LiveFrameState live)
    {
        var league = live.AreaInstance == 0 ? "" : _live.LeagueName(live.AreaInstance);
        var resolved = PriceLeague.Resolve(_settings.Pricing.League, league, _gameLeague);
        if (PriceLeague.IsAuto(_settings.Pricing.League)) _gameLeague = resolved;
        return resolved;
    }

    /// <summary>Keeps the one shared price list on the right league and up to date.</summary>
    private void UpdatePrices(LiveFrameState live)
    {
        RitualCurrencyIcons.Initialize(RitualDir);
        LeagueProvider.EnsureLoaded();
        PoeNinjaPriceFetcher.Update(PriceCacheDir, _settings.Pricing.PriceSource, CurrentPriceLeague(live),
            _settings.Pricing.RefreshIntervalMin);
    }
}
