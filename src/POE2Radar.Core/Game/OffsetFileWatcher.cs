namespace POE2Radar.Core.Game;

/// <summary>Takes over a new offsets.json while the overlay runs, so nothing has to be restarted after a scan.</summary>
public sealed class OffsetFileWatcher(string path, string gameBuild)
{
    private DateTime _seen = Stamp(path);

    /// <summary>The result of loading the file, or null when it has not changed since the last look.</summary>
    public OffsetOverrides.LoadResult? Poll()
    {
        var stamp = Stamp(path);
        if (stamp == _seen) return null;
        _seen = stamp;
        return OffsetOverrides.Load(path, gameBuild);
    }

    private static DateTime Stamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; }
    }
}
