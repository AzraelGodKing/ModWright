namespace SteamCmdHelper.DropPod;

/// <summary>
/// Follows the game's log while it plays, for the Drop Pod's live log watch: each new read of the log is compared
/// with what was already seen, so only errors that are new this session are told about, once each.
/// </summary>
public sealed class LogWatch
{
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    long _length = -1;
    DateTime _written;

    public string Path { get; }
    public int Errors { get; private set; }
    /// <summary>The newest report, for the summary when the game closes.</summary>
    public LogReport? Last { get; private set; }

    public LogWatch(string path) => Path = path;

    /// <summary>True when the log changed since the last read (or there was none yet), so it is worth reading again.</summary>
    public bool Changed()
    {
        try
        {
            var fi = new FileInfo(Path);
            if (!fi.Exists) return false;
            if (fi.Length == _length && fi.LastWriteTimeUtc == _written) return false;
            (_length, _written) = (fi.Length, fi.LastWriteTimeUtc);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Takes a new read of the log; returns the error groups not seen before. A shorter log (the game started again) starts over.</summary>
    public List<LogIssue> Take(LogReport report)
    {
        if (Last != null && report.Lines < Last.Lines) _seen.Clear();
        Last = report;
        Errors = report.Errors;
        var fresh = new List<LogIssue>();
        foreach (var issue in report.Issues.Where(i => i.Level == LogLevel.Error))
            if (_seen.Add(issue.Title)) fresh.Add(issue);
        return fresh;
    }

    /// <summary>The notification text for new errors, naming the mod most likely at fault.</summary>
    public static string Describe(IReadOnlyList<LogIssue> fresh, Func<string, string> name)
    {
        var first = fresh[0];
        var blamed = first.Mods.FirstOrDefault() is { } b ? name(b.Mod) : null;
        var head = fresh.Count == 1 ? "New error in the game's log" : $"{fresh.Count} new errors in the game's log";
        var title = first.Title.Length > 140 ? first.Title[..137] + "..." : first.Title;
        return head + (blamed != null ? $", most likely from {blamed}" : "") + ": " + title;
    }

    /// <summary>The line for the Drop Pod when the game closed.</summary>
    public string Summary(Func<string, string> name)
    {
        if (Last == null || Errors == 0) return "The game closed. Its log had no errors.";
        var top = Last.ErrorsByMod.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{name(kv.Key)} ({kv.Value})").ToList();
        return $"The game closed with {Errors} error{(Errors == 1 ? "" : "s")} in its log" + (top.Count > 0 ? ", most from " + string.Join(", ", top) : "") + ". Read the log for details.";
    }
}
