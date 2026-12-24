using System.Numerics;
using POE2Radar.Core.Game;
using POE2Radar.Overlay.Input;
using POE2Radar.Overlay.Navigation;
using POE2Radar.Overlay.Native;
using Vector2 = System.Numerics.Vector2;

namespace POE2Radar.Overlay;

/// <summary>
/// The Focus buttons of the Atlas settings: drag the Atlas with the mouse until the wanted map is in the middle. One click is one
/// move. It stops as soon as the user moves the mouse or presses Escape, the Atlas closes, or the game is not in front.
/// </summary>
public sealed partial class RadarApp
{
    private int _atlasFocusRunning;
    private string _atlasFocusStatus = "";
    private string _atlasFocusRule = "";
    private readonly HashSet<(int X, int Y)> _atlasFocusShown = new();

    /// <summary>Goes to the nearest map matching <paramref name="rule"/> ("content:Breach", "name:Savannah" or "search"); again: to the next one.</summary>
    private void FocusAtlas(string rule)
    {
        if (!_atlasOpen) { _atlasFocusStatus = "Open the Atlas first"; return; }
        if (Interlocked.Exchange(ref _atlasFocusRunning, 1) == 1) return;

        ResolveGameClientSize(out var width, out var height);
        var screen = new Vector2(width, height);
        List<Poe2Atlas.AtlasNodeLive> nodes;
        lock (_atlasNodesCacheLock) nodes = [.. _atlasNodesCache];
        var search = AtlasSearch.Parse(_settings.AtlasSearchQuery, _settings.AtlasLanguage);
        var found = nodes.Where(n => rule == "search"
            ? !search.IsEmpty && search.Matches(n.MapName, n.MapCode, n.Tags, n.Badges)
            : AtlasRouteEntryMatches(n, rule)).ToList();
        if (found.Any(n => !n.Completed)) found.RemoveAll(n => n.Completed);

        if (rule == "search") rule += ":" + _settings.AtlasSearchQuery;
        if (_atlasFocusRule != rule) { _atlasFocusRule = rule; _atlasFocusShown.Clear(); }
        if (found.All(n => _atlasFocusShown.Contains(n.Grid))) _atlasFocusShown.Clear();
        var target = found.Where(n => !_atlasFocusShown.Contains(n.Grid))
            .Select(n => (Node: n, Center: _atlas.ReadCenter(n.Element, width, height)))
            .Where(n => n.Center is not null)
            .OrderBy(n => Vector2.Distance(ToNumerics(n.Center!.Value), screen / 2))
            .FirstOrDefault();
        if (target.Center is null)
        {
            _atlasFocusStatus = "Not on this Atlas";
            Volatile.Write(ref _atlasFocusRunning, 0);
            return;
        }
        _atlasFocusShown.Add(target.Node.Grid);
        var title = $"{target.Node.MapName} ({_atlasFocusShown.Count} of {found.Count})";
        _atlasFocusStatus = $"Going to {title}...";
        Task.Run(() =>
        {
            try
            {
                _atlasFocusStatus = MoveAtlasTo(target.Node.Element, nodes, screen) is { } problem ? $"{title}: {problem}" : title;
            }
            catch (Exception ex)
            {
                _atlasFocusStatus = "Could not move the Atlas";
                Console.Error.WriteLine($"[atlas] focus failed: {ex.Message}");
            }
            finally { Volatile.Write(ref _atlasFocusRunning, 0); }
        });
    }

    private static Vector2 ToNumerics(Core.Game.Vector2 v) => new(v.X, v.Y);

    /// <summary>Null when the map is in the middle, else why it stopped.</summary>
    private string? MoveAtlasTo(nint element, List<Poe2Atlas.AtlasNodeLive> nodes, Vector2 screen)
    {
        const int leftButton = 0x01, escape = 0x1B;
        static bool Down(int key) => (OverlayNative.GetAsyncKeyState(key) & 0x8000) != 0;

        // The click on our button has to end first, and the click took the focus from the game.
        for (var i = 0; i < 100 && Down(leftButton); i++) Thread.Sleep(10);
        if (Down(leftButton)) return "stopped";
        OverlayNative.SetForegroundWindow(_gameHwnd);
        for (var i = 0; i < 30 && !IsGameFocused(); i++) Thread.Sleep(10);

        if (!OverlayNative.GetCursorPos(out var home)) return "stopped";
        var cursor = home;
        bool Interrupted() => !_atlasOpen || !IsGameFocused() || Down(escape)
            || !OverlayNative.GetCursorPos(out var now) || Math.Abs(now.X - cursor.X) > 6 || Math.Abs(now.Y - cursor.Y) > 6;
        bool MoveTo(Vector2 at)
        {
            var point = new OverlayNative.POINT { X = (int)at.X, Y = (int)at.Y };
            if (!OverlayNative.ClientToScreen(_gameHwnd, ref point) || !SendInputNative.MoveCursor(point.X, point.Y)) return false;
            return OverlayNative.GetCursorPos(out cursor);
        }
        // Not where one of the overlay's own windows is: those take the mouse.
        bool OverGame(Vector2 at)
        {
            if (Interrupted() || !MoveTo(at)) return false;
            Thread.Sleep(35);
            return OverlayNative.IsWindowOfProcess(cursor, _process.ProcessId);
        }

        var stuck = 0;
        try
        {
            for (var drag = 0; drag < 60; drag++)
            {
                if (Interrupted()) return "stopped";
                if (_atlas.ReadCenter(element, screen.X, screen.Y) is not { } before) return "the map is gone";
                var move = screen / 2 - ToNumerics(before);
                if (move.Length() < 40f) return null;

                var blocked = nodes.Select(n => _atlas.ReadRect(n.Element, screen.X, screen.Y)).Where(r => r is not null)
                    .Select(r => new Vector4(r!.Value.X, r.Value.Y, r.Value.W, r.Value.H))
                    .Where(r => r.X < screen.X && r.Y < screen.Y && r.X + r.Z > 0 && r.Y + r.W > 0).ToList();
                if (AtlasPan.Next(screen, move, blocked, OverGame) is not { } way)
                    return Interrupted() ? "stopped" : "no free place to drag, move the settings window aside";
                if (Interrupted()) return "stopped";

                SendInputNative.LeftButton(down: true);
                try
                {
                    Thread.Sleep(25);
                    const int steps = 10;
                    for (var i = 1; i <= steps; i++)
                    {
                        if (Interrupted() || !MoveTo(Vector2.Lerp(way.From, way.To, i / (float)steps))) return "stopped";
                        Thread.Sleep(9);
                    }
                    Thread.Sleep(30);
                }
                finally { SendInputNative.LeftButton(down: false); }

                // The Atlas may glide on a little; measure when it stands still.
                var last = ToNumerics(before);
                for (var i = 0; i < 25; i++)
                {
                    Thread.Sleep(20);
                    if (_atlas.ReadCenter(element, screen.X, screen.Y) is not { } now) return "the map is gone";
                    var moved = Vector2.Distance(last, ToNumerics(now));
                    last = ToNumerics(now);
                    if (i > 1 && moved < 0.5f) break;
                }
                stuck = Vector2.Distance(last, ToNumerics(before)) < 5f ? stuck + 1 : 0;
                if (stuck == 2) return "the Atlas does not move further";
            }
            return "too far, press again";
        }
        finally
        {
            // Give the mouse back where it was, unless the user has it already.
            if (!Interrupted()) SendInputNative.MoveCursor(home.X, home.Y);
        }
    }
}
