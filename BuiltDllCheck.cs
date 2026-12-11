using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SteamCmdHelper;

/// <summary>How much a <see cref="BuiltDllCheck"/> finding matters: Block stops the upload unless the user overrides it.</summary>
public enum DllCheckLevel { Block, Warn }

public sealed record DllFinding(DllCheckLevel Level, string Message);

/// <summary>
/// Catches a mod about to ship DLLs from an older build than its Defs and code (DLLs are usually not in git, so nothing
/// else notices). Three checks: a type the Defs name in the mod's own namespace that no shipped DLL has, a DLL written
/// before the newest change under Source, and version folders that ship the very same DLL.
/// </summary>
public static class BuiltDllCheck
{
    static readonly Regex VersionFolder = new(@"^\d+\.\d+$");
    static readonly Regex TypeName = new(@"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)+(\+[A-Za-z_]\w*)*$");

    /// <summary>Namespaces of the game and its libraries: a mod may add types to them, but a Def naming one is not a sign of the mod's own code.</summary>
    static readonly HashSet<string> SharedRoots = new(StringComparer.Ordinal) { "Verse", "RimWorld", "LudeonTK", "System", "Microsoft", "Mono", "Unity", "UnityEngine", "HarmonyLib", "Harmony" };

    /// <summary>A DLL written this long before a source file still counts as built from it (FAT keeps times to 2 seconds).</summary>
    static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Checks the mod in <paramref name="package"/> (a mod folder or a staged package). <paramref name="sourceMod"/> is the
    /// mod folder whose Source the DLLs are compared with by time; null skips that check (an upload from another commit).
    /// </summary>
    public static List<DllFinding> Check(string package, string? sourceMod)
    {
        var findings = new List<DllFinding>();
        var sets = LoadSets(package);
        var ours = sets.SelectMany(s => s.Dlls).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(d => Read(d).Roots).ToHashSet(StringComparer.Ordinal);
        if (ours.Count > 0)
            foreach (var set in sets)
            {
                var have = set.Dlls.SelectMany(d => Read(d).Types).ToHashSet(StringComparer.Ordinal);
                var missing = set.Xml.SelectMany(TypesNamedIn).Where(t => ours.Contains(t.Split('.')[0]) && !have.Contains(t))
                    .Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
                if (missing.Count == 0) continue;
                var where = set.Name.Length > 0 ? $"RimWorld {set.Name}: " : "";
                findings.Add(new(DllCheckLevel.Block, set.Dlls.Count == 0
                    ? $"{where}the Defs name {PackageCheck.Examples(missing)}, but no DLL is shipped for it"
                    : $"{where}the Defs name {PackageCheck.Examples(missing)}, which {string.Join(", ", set.Dlls.Select(d => Rel(package, d)))} "
                      + $"do{(set.Dlls.Count == 1 ? "es" : "")} not have, so the DLL is from an older build than the XML"));
            }
        if (sourceMod != null) findings.AddRange(OlderThanSource(sourceMod));
        if (Projects(sourceMod ?? package).Count > 1) findings.AddRange(SameInEveryVersion(package, sets));
        return findings;
    }

    /// <summary>The upload's stop message for the Block findings.</summary>
    public static string StopMessage(IReadOnlyList<string> blocks) =>
        "The DLLs look out of date: " + string.Join("; ", blocks) + ". Rebuild the mod (or tick Rebuild out-of-date DLLs under Options > Uploading) and upload again.";

    // ------------------------------------------------------------ what RimWorld loads

    /// <summary>One game version's DLLs and Def/Patch XML (Name "" for a mod without version folders).</summary>
    public sealed record LoadSet(string Name, List<string> Dlls, List<string> Xml);

    /// <summary>
    /// For each game version, the DLLs and Def/Patch XML RimWorld loads: the folders loadFolders.xml lists, else the mod's
    /// root, Common and the version folder. A mod without version folders is one set with no name.
    /// </summary>
    public static List<LoadSet> LoadSets(string mod)
    {
        var sets = new List<(string Name, List<string> Folders)>();
        var loadFolders = FileIn(mod, "loadFolders.xml");
        XElement? root = null;
        if (loadFolders != null)
            try { root = XDocument.Load(loadFolders).Root; }
            catch (XmlException) { } // RimWorldLint reports broken XML
        if (root != null)
            foreach (var v in root.Elements())
                sets.Add((v.Name.LocalName.TrimStart('v', 'V'), v.Elements("li").Select(li => li.Value.Trim().Trim('/', '\\')).Distinct().ToList()));
        else
        {
            var common = Directory.Exists(Path.Combine(mod, "Common")) ? new[] { "", "Common" } : new[] { "" };
            var versions = Directory.GetDirectories(mod).Select(Path.GetFileName).Where(n => VersionFolder.IsMatch(n!)).OrderBy(n => n).ToList();
            if (versions.Count == 0) sets.Add(("", common.ToList()));
            foreach (var v in versions) sets.Add((v!, common.Append(v!).ToList()));
        }
        return sets.Select(s =>
        {
            var dirs = s.Folders.Select(f => f.Length == 0 ? mod : Path.Combine(mod, ProjectConfig.Norm(f))).Where(Directory.Exists).ToList();
            return new LoadSet(s.Name,
                dirs.SelectMany(d => FilesIn(Path.Combine(d, "Assemblies"), "*.dll", SearchOption.TopDirectoryOnly)).ToList(),
                dirs.SelectMany(d => new[] { "Defs", "Patches" }.SelectMany(x => FilesIn(Path.Combine(d, x), "*.xml", SearchOption.AllDirectories))).ToList());
        }).ToList();
    }

    /// <summary>
    /// What RimWorld <paramref name="version"/> ("1.6") loads of the mod: that version's set, else the newest one, else
    /// the only one. Null when the mod has nothing at all.
    /// </summary>
    public static LoadSet? SetFor(string mod, string? version)
    {
        var sets = LoadSets(mod);
        return sets.FirstOrDefault(s => version != null && s.Name == version)
               ?? sets.Where(s => VersionFolder.IsMatch(s.Name)).MaxBy(s => Version.Parse(s.Name))
               ?? sets.FirstOrDefault();
    }

    // ------------------------------------------------------------ types in Defs

    static readonly Dictionary<string, (DateTime Time, long Size, List<string> Names)> XmlCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every dotted type name in a Def or Patch file: Class="..." attributes and elements whose whole text is one (thingClass, placeWorkers, ...).</summary>
    static List<string> TypesNamedIn(string xml) => Cached(XmlCache, xml, () =>
    {
        var names = new List<string>();
        try
        {
            foreach (var e in XDocument.Load(xml).Descendants())
            {
                if (e.Attribute("Class")?.Value.Trim() is { } c && TypeName.IsMatch(c)) names.Add(c);
                if (!e.HasElements && e.Value.Trim() is var t && TypeName.IsMatch(t)) names.Add(t);
            }
        }
        catch (XmlException) { }
        return names;
    }) ?? new();

    // ------------------------------------------------------------ types in DLLs

    sealed record DllTypes(HashSet<string> Types, HashSet<string> Roots);

    static readonly Dictionary<string, (DateTime Time, long Size, DllTypes Names)> DllCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The DLL's types ("Ns.Outer+Inner") and the first parts of its own namespaces, read from its metadata without loading it.</summary>
    static DllTypes Read(string dll) => Cached(DllCache, dll, () =>
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (!pe.HasMetadata) return new DllTypes(types, new());
            var md = pe.GetMetadataReader();
            foreach (var h in md.TypeDefinitions) types.Add(FullName(md, md.GetTypeDefinition(h)));
        }
        catch (BadImageFormatException) { }
        var roots = types.Where(t => t.Contains('.')).Select(t => t.Split('.')[0]).Where(r => !SharedRoots.Contains(r)).ToHashSet(StringComparer.Ordinal);
        return new DllTypes(types, roots);
    }) ?? new DllTypes(new(), new());

    static string FullName(MetadataReader md, TypeDefinition t)
    {
        var name = md.GetString(t.Name);
        if (t.GetDeclaringType() is { IsNil: false } outer) return FullName(md, md.GetTypeDefinition(outer)) + "+" + name;
        var ns = md.GetString(t.Namespace);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    // ------------------------------------------------------------ built before the code changed

    /// <summary>A Block for each DLL a project under Source builds that is older than the newest .cs or .csproj there.</summary>
    static IEnumerable<DllFinding> OlderThanSource(string mod)
    {
        var source = Path.Combine(mod, "Source");
        if (!Directory.Exists(source)) yield break;
        var files = SourceFiles(source).ToList();
        var projects = Projects(mod);
        if (projects.Count == 0) yield break;
        var names = projects.Select(AssemblyNameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newest = files.Select(f => new FileInfo(f)).MaxBy(f => f.LastWriteTimeUtc)!;
        var dlls = LoadSets(mod).SelectMany(s => s.Dlls).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => names.Contains(Path.GetFileNameWithoutExtension(d))).OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
        foreach (var dll in dlls)
        {
            var built = File.GetLastWriteTimeUtc(dll);
            if (built + Slack >= newest.LastWriteTimeUtc) continue;
            yield return new(DllCheckLevel.Block, $"{Rel(mod, dll)} was built {built.ToLocalTime():d MMM HH:mm}, before the last change to {Rel(mod, newest.FullName)} ({newest.LastWriteTime:d MMM HH:mm})");
        }
    }

    /// <summary>The .csproj files under the mod's Source folder.</summary>
    public static List<string> Projects(string mod)
    {
        var source = Path.Combine(mod, "Source");
        return Directory.Exists(source) ? SourceFiles(source).Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList() : new();
    }

    static IEnumerable<string> SourceFiles(string dir)
    {
        foreach (var f in FilesIn(dir, "*.*", SearchOption.TopDirectoryOnly))
            if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) yield return f;
        string[] dirs;
        try { dirs = Directory.GetDirectories(dir); } catch (IOException) { yield break; } catch (UnauthorizedAccessException) { yield break; }
        foreach (var d in dirs)
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.') || name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("bin", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var f in SourceFiles(d)) yield return f;
        }
    }

    /// <summary>The project's AssemblyName, else its file name (what MSBuild names the DLL).</summary>
    static string AssemblyNameOf(string csproj)
    {
        try
        {
            if (XDocument.Load(csproj).Descendants().FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value.Trim() is { Length: > 0 } n) return n;
        }
        catch (XmlException) { }
        return Path.GetFileNameWithoutExtension(csproj);
    }

    // ------------------------------------------------------------ one DLL for every version

    /// <summary>
    /// A warning for each DLL that two or more game versions ship byte for byte. Only asked when Source has a project per
    /// version: then one of them was never rebuilt (a mod with one project may copy its DLL on purpose).
    /// </summary>
    static IEnumerable<DllFinding> SameInEveryVersion(string mod, List<LoadSet> sets)
    {
        var named = sets.Where(s => s.Name.Length > 0).ToList();
        if (named.Count < 2) yield break;
        // DLLs every version loads from one shared folder (root or Common) are meant to be the same.
        var shared = named.Select(s => s.Dlls.ToHashSet(StringComparer.OrdinalIgnoreCase)).Aggregate((a, b) => { a.IntersectWith(b); return a; });
        var copies = named.SelectMany(s => s.Dlls).Where(d => !shared.Contains(d)).Distinct(StringComparer.OrdinalIgnoreCase)
            .GroupBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1);
        foreach (var g in copies)
        {
            var paths = g.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            if (paths.Select(Hash).Distinct().Count() == 1)
                yield return new(DllCheckLevel.Warn, $"{string.Join(" and ", paths.Select(p => Rel(mod, p)))} are the same file: was each built from its own project, or is one left over?");
        }
    }

    static string Hash(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    // ------------------------------------------------------------ helpers

    static T? Cached<T>(Dictionary<string, (DateTime Time, long Size, T Value)> cache, string file, Func<T> read) where T : class
    {
        FileInfo info;
        try { info = new FileInfo(file); if (!info.Exists) return null; } catch { return null; }
        lock (cache)
            if (cache.TryGetValue(file, out var hit) && hit.Time == info.LastWriteTimeUtc && hit.Size == info.Length) return hit.Value;
        T value;
        try { value = read(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        lock (cache) cache[file] = (info.LastWriteTimeUtc, info.Length, value);
        return value;
    }

    static string[] FilesIn(string dir, string pattern, SearchOption option)
    {
        try { return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern, option) : Array.Empty<string>(); }
        catch (IOException) { return Array.Empty<string>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>The file in <paramref name="dir"/> with this name in any letter case (RimWorld reads LoadFolders.xml too).</summary>
    static string? FileIn(string dir, string name) =>
        FilesIn(dir, "*.xml", SearchOption.TopDirectoryOnly).FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));

    static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}

/// <summary>What to do about out-of-date DLLs (<see cref="BuiltDllCheck"/>) when uploading.</summary>
public enum StaleDllChoice { Stop, UploadAnyway, Rebuild }
