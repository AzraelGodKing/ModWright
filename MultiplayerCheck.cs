namespace SteamCmdHelper;

/// <summary>One thing in a mod's code that can make Multiplayer players' games drift apart (desync).</summary>
/// <param name="Risk">What it uses, in a few words ("System.Random").</param>
/// <param name="Where">The mod's methods that use it ("Ns.Type.Method"), first few.</param>
public sealed record MpFinding(string Dll, string Risk, string Why, IReadOnlyList<string> Where, int Count);

/// <summary>
/// A static look for what desyncs RimWorld Multiplayer: randomness and clocks that differ per PC, used from the mod's
/// own code. Each player's game must make the same choices in the same order, which <c>Verse.Rand</c> does (Multiplayer
/// seeds it) and <c>System.Random</c>, Unity's random, the wall clock or a new Guid don't. It reads the DLL only, so
/// it can't tell a harmless use (a random colour on screen) from a harmful one (a random outcome): it points at where
/// to look. A mod that uses the Multiplayer API is told which syncing it already does.
/// </summary>
public static class MultiplayerCheck
{
    sealed record Rule(string Risk, string Why, Func<UsedMember, bool> Match);

    static readonly Rule[] Rules =
    {
        new("System.Random", "a new System.Random gives each player different numbers; use Verse.Rand (seeded by Multiplayer)",
            u => u.Type == "System.Random" && u.Name == ".ctor"),
        new("UnityEngine.Random", "Unity's random isn't synced between players; use Verse.Rand for anything that changes the game",
            u => u.Type == "UnityEngine.Random"),
        new("The clock (DateTime.Now, Stopwatch, Time.time)", "the time on each PC differs; game logic should count ticks (Find.TickManager.TicksGame)",
            u => (u.Type == "System.DateTime" && u.Name is "get_Now" or "get_UtcNow" or "get_Today")
                 || (u.Type == "System.Environment" && u.Name is "get_TickCount" or "get_TickCount64")
                 || (u.Type == "System.Diagnostics.Stopwatch" && u.Name is "StartNew" or "get_Elapsed" or "get_ElapsedMilliseconds" or "get_ElapsedTicks")
                 || (u.Type == "UnityEngine.Time" && u.Name is "get_time" or "get_realtimeSinceStartup" or "get_unscaledTime" or "get_deltaTime" or "get_frameCount")),
        new("Guid.NewGuid", "a new Guid is different on every PC; use the game's id numbers (Find.UniqueIDsManager)",
            u => u.Type == "System.Guid" && u.Name == "NewGuid"),
        new("GetHashCode on text", "string hash codes can differ between PCs; don't use them to pick or order things",
            u => u.Type == "System.String" && u.Name == "GetHashCode"),
        new("Threads and tasks", "work on another thread runs at a different moment on each PC; keep game changes on the main thread",
            u => (u.Type == "System.Threading.Thread" && u.Name == ".ctor") || (u.Type == "System.Threading.Tasks.Task" && u.Name is "Run" or "Factory")
                 || (u.Type == "System.Threading.ThreadPool" && u.Name == "QueueUserWorkItem")),
    };

    /// <summary>The Multiplayer API's attributes and calls a mod uses to sync, by name.</summary>
    static readonly string[] SyncApi = { "SyncMethod", "SyncField", "SyncWorker", "RegisterSyncMethod", "RegisterSyncField", "RegisterSyncWorker", "RegisterSyncDelegate" };

    public sealed record Report(List<MpFinding> Findings, bool UsesApi, IReadOnlyList<string> ApiUsed);

    /// <summary>Checks the mod's DLLs for <paramref name="gameVersion"/> (or its newest).</summary>
    public static Report Check(string modDir, string? gameVersion = null)
    {
        var dlls = BuiltDllCheck.SetFor(modDir, gameVersion)?.Dlls ?? new List<string>();
        var findings = new List<MpFinding>();
        var api = new SortedSet<string>(StringComparer.Ordinal);
        var usesApi = false;
        foreach (var dll in dlls)
        {
            var name = Path.GetFileNameWithoutExtension(dll);
            if (name.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) || name.Equals("0MultiplayerAPI", StringComparison.OrdinalIgnoreCase)) continue;
            if (DllScanCache.Get(dll) is not { } scan) continue;
            if (scan.References.Contains("0MultiplayerAPI") || scan.References.Contains("Multiplayer")) usesApi = true;
            foreach (var u in scan.Used.Where(u => u.Type.StartsWith("Multiplayer.API", StringComparison.Ordinal)))
                if (SyncApi.FirstOrDefault(s => u.Type.EndsWith(s + "Attribute", StringComparison.Ordinal) || u.Name == s) is { } s) api.Add(s);
            findings.AddRange(Check(scan));
        }
        return new Report(findings, usesApi, api.ToList());
    }

    public static List<MpFinding> Check(DllScan scan)
    {
        var list = new List<MpFinding>();
        foreach (var rule in Rules)
        {
            var uses = scan.Uses.Where(u => rule.Match(u.Member) && !DrawingOnly(scan, u.In)).ToList();
            if (uses.Count == 0) continue;
            var where = uses.Select(u => Readable(u.In)).Distinct(StringComparer.Ordinal).ToList();
            list.Add(new MpFinding(Path.GetFileName(scan.Path), rule.Risk, rule.Why, where.Take(5).ToList(), where.Count));
        }
        return list;
    }

    /// <summary>Method names of code that only draws or fills a window, which each PC runs on its own without changing the game.</summary>
    static readonly System.Text.RegularExpressions.Regex DrawingMethod = new(
        @"Draw|OnGUI|FillTab|DoWindowContents|DoSettingsWindowContents|WindowUpdate|Update$|InspectString|GetDescription|GetTooltip|Tip$|Label$|LabelCap$|Gizmo_|GizmoOnGUI|Visual|Overlay|Shader|SetParams",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Base classes (the first outside the mod) of windows, tabs and settings screens.</summary>
    static readonly string[] DrawingBases = { "Verse.Window", "RimWorld.MainTabWindow", "Verse.Dialog_", "RimWorld.ITab", "Verse.ITab", "Verse.Mod", "Verse.Gizmo", "Verse.Command", "Verse.Graphic", "RimWorld.Alert" };

    /// <summary>True for a use inside drawing or window code: per-PC on purpose, so not a desync.</summary>
    static bool DrawingOnly(DllScan scan, string where)
    {
        var name = Readable(where);
        var dot = name.LastIndexOf('.');
        if (dot > 0 && DrawingMethod.IsMatch(name[(dot + 1)..].Replace(" (lambda)", ""))) return true;
        var type = where[..Math.Max(0, where.LastIndexOf('.'))];
        var plus = type.IndexOf("+<", StringComparison.Ordinal);
        if (plus > 0) type = type[..plus];
        for (var (t, depth) = (type, 0); t.Length > 0 && depth < 12; depth++)
        {
            if (!scan.Types.Contains(t)) return DrawingBases.Any(b => t.StartsWith(b, StringComparison.Ordinal));
            t = scan.BaseTypes.GetValueOrDefault(t, "");
        }
        return false;
    }

    /// <summary>"Ns.Type+&lt;&gt;c__DisplayClass5_0.&lt;GetGizmos&gt;b__0" as "Ns.Type.GetGizmos (lambda)".</summary>
    public static string Readable(string where)
    {
        var m = System.Text.RegularExpressions.Regex.Match(where, @"^(?<type>[^+<]+)(\+[^.]*)?\.<(?<method>[^>]+)>.*$");
        if (m.Success) return $"{m.Groups["type"].Value}.{m.Groups["method"].Value} (lambda)";
        var plus = where.IndexOf("+<", StringComparison.Ordinal);
        if (plus > 0 && System.Text.RegularExpressions.Regex.Match(where, @"\+<(?<method>[^>]+)>d__\d+\.MoveNext$") is { Success: true } it)
            return $"{where[..plus]}.{it.Groups["method"].Value}";
        return where;
    }

    /// <summary>The report as plain lines, for the log and the command line.</summary>
    public static IEnumerable<string> Describe(Report r)
    {
        if (r.Findings.Count == 0) yield return "No randomness, clocks or threads that desync Multiplayer were found in the code (drawing and window code is left out: each PC runs it on its own).";
        foreach (var f in r.Findings)
            yield return $"{f.Dll}: {f.Risk} in {f.Count} method{(f.Count == 1 ? "" : "s")} ({string.Join(", ", f.Where)}{(f.Count > f.Where.Count ? ", ..." : "")}): {f.Why}.";
        yield return r.UsesApi
            ? "Uses the Multiplayer API" + (r.ApiUsed.Count > 0 ? " (" + string.Join(", ", r.ApiUsed) + ")" : "") + ": gizmo and menu actions that change the game should go through a sync method."
            : "Doesn't use the Multiplayer API: any button, gizmo or menu option that changes the game runs on one PC only, unless the mod is marked as client-side only.";
    }
}
