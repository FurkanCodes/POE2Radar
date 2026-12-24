using POE2Radar.Core.Game;
using POE2Radar.Overlay.Pickup;
using POE2Radar.Overlay.Pricing;

namespace POE2Radar.Overlay;

/// <summary>
/// Prices next to the names of dropped items, like GameHelper's LootValue. This only decides which label gets which price; the
/// drawing code reads where the label is right before each frame.
/// </summary>
public sealed partial class RadarApp
{
    private const int LootValueScanHz = 6;
    private readonly PerformanceCadence _lootValueCadence = new();
    private readonly PerformanceCadence _lootPriceCadence = new();
    private readonly Dictionary<(nint Address, uint Id), Poe2Live.StashValueSlot> _groundItems = new();
    private (nint Area, int Offsets) _groundItemsFor;
    private volatile LootValueLabels _lootValueLabels = LootValueLabels.Empty;

    /// <summary>Next to nothing is still a price: "&lt;0.1 ex" instead of "0 ex".</summary>
    internal static string LootPriceText(double value, string currency)
        => value >= (currency == "divine" ? 0.01 : 0.1) ? FormatStashValue(value, currency)
            : "<" + (currency == "divine" ? FormatStashValue(0.01, currency) : FormatStashValue(0.1, currency));

    /// <summary>World thread.</summary>
    private void RefreshLootValues(nint inGameState, nint area, Poe2Live.EntityDot[] entities)
    {
        var s = _settings.LootValue;
        if (!s.Enabled) { _lootValueLabels = LootValueLabels.Empty; return; }
        if (!_lootValueCadence.IsDue(LootValueScanHz)) return;
        if (_groundItemsFor != (area, OffsetOverrides.Version))
        {
            _groundItems.Clear();
            _groundItemsFor = (area, OffsetOverrides.Version);
        }

        var ground = entities.Where(e => IsGroundItem(e) && e.ItemMetadata is not null).ToArray();
        var keys = ground.Select(e => (e.Address, e.Id)).ToHashSet();
        foreach (var gone in _groundItems.Keys.Where(k => !keys.Contains(k)).ToArray()) _groundItems.Remove(gone);

        var items = new List<(Poe2Live.EntityDot Dot, Poe2Live.StashValueSlot Slot, string Name, double Ex, PoeNinjaPrice? Price)>();
        foreach (var dot in ground)
        {
            if (!_groundItems.TryGetValue((dot.Address, dot.Id), out var slot))
            {
                if (_worldLive.ReadGroundItem(dot.Address) is not { BaseItemName.Length: > 0 } read) continue;
                _groundItems[(dot.Address, dot.Id)] = slot = read;
            }
            var price = PriceItem(slot, out var name);
            items.Add((dot, slot, name, price is null ? 0 : PoeNinjaPriceFetcher.GetDisplayPrice(price, 1).Value, price));
        }

        // Searching the labels is the expensive part, so only when there is something to show.
        ResolveGameClientSize(out var width, out var height);
        if (width <= 0 || height <= 0 || !items.Any(i => i.Price is not null && i.Ex >= s.HideBelowEx)
            || _worldLive.CameraMatrix(inGameState) is not { Length: >= 16 } camera)
        {
            _lootValueLabels = LootValueLabels.Empty;
            return;
        }

        var texts = _worldLive.ScanLootLabels(inGameState)
            .Select(l => (l.El, l.Text, Parent: _worldLive.UiElementParent(l.El), Names: LootLabelText.Names(_worldLive.UiElementText(l.El))))
            .ToArray();
        var known = items.SelectMany(i => new[] { i.Name, i.Slot.BaseItemName }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = LootLabelText.GroundList(texts.Select(t => (t.Parent, t.Names.Overlaps(known))));
        var labels = texts.Where(t => t.Parent == list && list != 0)
            .Select(t => (t.El, t.Text, t.Names, Ok: _worldLive.TryUiElementRect(t.El, width, height, out var x, out var y, out var w, out var h),
                X: x + w * 0.5f, Y: y + h * 0.5f))
            .Where(t => t.Ok).ToArray();

        // Items without a price take part too, so the price of a big stack never lands on the small one beside it.
        var matches = PickupLabelMatcher.Match(
            items.Select((item, i) =>
            {
                var at = ProjectPickupWorld(item.Dot.World, camera, width, height);
                var name = labels.Any(l => l.Names.Contains(item.Name)) ? item.Name : item.Slot.BaseItemName;
                return new PickupMatchItem(i, name, at.X, at.Y);
            }).ToArray(),
            labels.Select((l, i) => new PickupMatchLabel(i, l.X, l.Y, l.Names)).ToArray(), 0f);

        var result = new List<LootValueLabel>();
        foreach (var match in matches)
        {
            var (_, slot, name, ex, price) = items[match.ItemIndex];
            var label = labels[match.LabelIndex];
            // Uncut gems: the price depends on the level, which only the label tells.
            if (label.Names.FirstOrDefault(n => n.Contains("(Level ", StringComparison.OrdinalIgnoreCase)) is { } withLevel
                && PoeNinjaPriceFetcher.GetPrice(withLevel) is { } exact)
                (price, ex) = (exact, PoeNinjaPriceFetcher.GetDisplayPrice(exact, 1).Value);
            if (price is null || ex < s.HideBelowEx) continue;
            var (value, currency) = PoeNinjaPriceFetcher.GetDisplayPrice(price, s.DisplayCurrency);
            var reveal = s.NameUnidentifiedUniques && slot is { Rarity: Poe2Live.Rarity.Unique, Identified: false }
                && !label.Names.Contains(name) ? name : "";
            result.Add(new LootValueLabel(label.El, label.Text, LootPriceText(value, currency), reveal, ex >= s.HighlightMinEx));
        }
        _lootValueLabels = new LootValueLabels(result.ToArray(), _worldLive.SidePanels(inGameState, width, height).ToArray());
    }
}
