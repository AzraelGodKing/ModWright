using SteamCmdHelper.DropPod;

namespace SteamCmdHelper;

/// <summary>One way a mod's code no longer fits the game it was checked against.</summary>
/// <param name="Dll">The mod's DLL, by file name.</param>
/// <param name="What">"Harmony patch" or "Uses".</param>
public sealed record ImpactFinding(string Dll, string What, string Target, string Problem);

/// <summary>
/// Checks a mod's DLLs against a RimWorld build (its Assembly-CSharp.dll), the way the game itself would only find out
/// at load or mid-game: every game type, method and field the code uses must still be there with the same parameter
/// count, and every declared Harmony patch must still find its method, with parameter names the method still has
/// (Harmony fills a patch's arguments by name, so a renamed parameter breaks the patch without any build error).
/// </summary>
public static class GameUpdateImpact
{
    /// <summary>Where the game keeps its code, under its install folder: the Managed folder of any "*_Data" folder (Windows, Linux), or the Mac app's.</summary>
    public static string? GameDll(string gameFolder)
    {
        try
        {
            foreach (var data in Directory.GetDirectories(gameFolder, "*_Data"))
                if (Path.Combine(data, "Managed", "Assembly-CSharp.dll") is var dll && File.Exists(dll)) return dll;
            var mac = Path.Combine(gameFolder, "RimWorldMac.app", "Contents", "Resources", "Data", "Managed", "Assembly-CSharp.dll");
            return File.Exists(mac) ? mac : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Checks the mod's DLLs for <paramref name="gameVersion"/> ("1.6") against <paramref name="gameDll"/>.</summary>
    public static List<ImpactFinding> Check(string modDir, string gameDll, string? gameVersion)
    {
        var game = DllScanCache.Get(gameDll) ?? throw new InvalidDataException(gameDll + " is not a .NET DLL that can be read.");
        var dlls = BuiltDllCheck.SetFor(modDir, gameVersion)?.Dlls ?? new List<string>();
        return dlls.Where(d => !IsLibrary(d)).SelectMany(d => Check(d, game)).ToList();
    }

    /// <summary>Copies of libraries many mods ship: not the mod's own code, and checked by their own authors.</summary>
    static bool IsLibrary(string dll) => Path.GetFileNameWithoutExtension(dll) is var n &&
        (n.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) || n.Equals("0MultiplayerAPI", StringComparison.OrdinalIgnoreCase) || n.StartsWith("System.", StringComparison.OrdinalIgnoreCase));

    public static List<ImpactFinding> Check(string dll, DllScan game)
    {
        var found = new List<ImpactFinding>();
        var name = Path.GetFileName(dll);
        var mod = DllScanCache.Get(dll);
        if (mod == null) return found;
        var index = new GameIndex(game);

        foreach (var u in mod.Used.Where(u => u.Assembly.Equals(game.AssemblyName, StringComparison.OrdinalIgnoreCase)).OrderBy(u => u.ToString(), StringComparer.Ordinal))
        {
            if (!game.Types.Contains(u.Type)) { found.Add(new(name, "Uses", u.Type, "the type is gone")); continue; }
            if (u.IsField)
            {
                if (index.HasField(u.Type, u.Name) == false) found.Add(new(name, "Uses", $"{u.Type}.{u.Name}", "the field is gone (it may be a property now)"));
            }
            else if (index.Overloads(u.Type, u.Name) is { } overloads)
            {
                if (overloads.Count == 0) found.Add(new(name, "Uses", $"{u.Type}.{u.Name}", "the method is gone"));
                else if (!overloads.Any(o => o.Params.Count == u.ParamCount))
                    found.Add(new(name, "Uses", $"{u.Type}.{u.Name}", $"no longer takes {u.ParamCount} argument{(u.ParamCount == 1 ? "" : "s")} (now {string.Join(" or ", overloads.Select(o => o.Params.Count).Distinct().Order())})"));
            }
        }

        foreach (var (info, patch, parameters) in HarmonyPatches.ReadWithParameters(dll).DistinctBy(p => (p.Info, p.Patch)))
        {
            var (type, method) = SplitTarget(info.Target);
            if (type.Length == 0) continue;
            // Only the game's own types are checked: a patch on another mod's or Unity's code is out of reach here.
            if (!game.Types.Contains(type))
            {
                if (type.StartsWith("Verse.", StringComparison.Ordinal) || type.StartsWith("RimWorld.", StringComparison.Ordinal))
                    found.Add(new(name, "Harmony patch", info.Target, $"{patch}: the type is gone"));
                continue;
            }
            if (index.Overloads(type, method) is not { } overloads) continue;
            if (overloads.Count == 0) { found.Add(new(name, "Harmony patch", info.Target, $"{patch}: the method is gone, so Harmony stops the mod at load")); continue; }
            var names = overloads.SelectMany(o => o.Params).ToHashSet(StringComparer.Ordinal);
            var lost = parameters.Where(p => !names.Contains(p)).ToList();
            if (lost.Count > 0)
                found.Add(new(name, "Harmony patch", info.Target,
                    $"{patch}: the method has no parameter named {string.Join(", ", lost)} any more (now {string.Join("; ", overloads.Select(o => "(" + string.Join(", ", o.Params) + ")").Distinct())}), so Harmony can't fill it"));
        }
        return found;
    }

    /// <summary>"Verse.Pawn.Tick" into ("Verse.Pawn", "Tick"); constructors ("Verse.Pawn..ctor") keep their leading dot.</summary>
    public static (string Type, string Method) SplitTarget(string target)
    {
        foreach (var ctor in new[] { "..ctor", "..cctor" })
            if (target.EndsWith(ctor, StringComparison.Ordinal)) return (target[..^ctor.Length], ctor[1..]);
        var dot = target.LastIndexOf('.');
        return dot <= 0 ? ("", target) : (target[..dot], target[(dot + 1)..]);
    }

    /// <summary>The game's methods and fields by type, following base types that are also the game's.</summary>
    sealed class GameIndex
    {
        readonly DllScan _game;
        readonly ILookup<(string, string), DefinedMethod> _methods;

        public GameIndex(DllScan game)
        {
            _game = game;
            _methods = game.Methods.ToLookup(m => (m.Type, m.Name));
        }

        IEnumerable<string> Chain(string type)
        {
            for (var t = type; t.Length > 0 && _game.Types.Contains(t); t = _game.BaseTypes.GetValueOrDefault(t, ""))
                yield return t;
        }

        /// <summary>True when the chain leaves the game's own types (a Unity or .NET base), where we can't see.</summary>
        bool Open(string type) => Chain(type).LastOrDefault() is { } last && _game.BaseTypes.GetValueOrDefault(last, "") is { Length: > 0 } outside && !_game.Types.Contains(outside)
                                  && outside != "System.Object";

        /// <summary>The overloads named <paramref name="name"/> on the type or its game bases; null when a base outside the game could hold it.</summary>
        public List<DefinedMethod>? Overloads(string type, string name)
        {
            var list = Chain(type).SelectMany(t => _methods[(t, name)]).ToList();
            return list.Count == 0 && Open(type) ? null : list;
        }

        public bool? HasField(string type, string name)
        {
            if (Chain(type).Any(t => _game.Fields.TryGetValue(t, out var f) && f.Contains(name))) return true;
            return Open(type) ? null : false;
        }
    }
}
