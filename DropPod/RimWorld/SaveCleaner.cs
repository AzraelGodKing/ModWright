using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace SteamCmdHelper.DropPod.RimWorld;

/// <summary>What a save still holds from mods that are gone: things of one def or objects of one class, and how many.</summary>
/// <param name="What">"Thing def Mod_Bench" or "Class ModNs.MapComponent_X".</param>
public sealed record SaveLeftover(string What, int Count);

/// <summary>What one mod left behind, for picking which mods to clean out.</summary>
/// <param name="DefNames">The mod's def names (with the defs RimWorld makes from them: blueprints, frames, corpses).</param>
/// <param name="Classes">The classes in the mod's DLLs.</param>
public sealed record RemovedMod(string Id, string Name, IReadOnlySet<string> DefNames, IReadOnlySet<string> Classes);

/// <summary>
/// Cleans a RimWorld save of what mods that are no longer active left in it, so it loads without a wall of red errors
/// (or at all): things, hediffs and other records made from the mods' defs, objects of the mods' classes (map and
/// world components above all), list entries naming their defs, and the mods themselves in the save's mod list. It
/// knows a mod's defs and classes only when the mod is still installed. A copy of the save is kept first.
/// </summary>
public static class SaveCleaner
{

    /// <summary>The defs RimWorld makes for a ThingDef on its own, which saves can hold too.</summary>
    static readonly string[] Implied = { "Blueprint_", "Blueprint_Install_", "Frame_", "Corpse_" };

    /// <summary>The def names and classes an installed mod brings, for <paramref name="gameVersion"/>; <paramref name="keep"/> (defs active mods also define) left out.</summary>
    public static RemovedMod Read(string id, string name, string folder, string? gameVersion, IReadOnlySet<string> keep)
    {
        var defs = new HashSet<string>(StringComparer.Ordinal);
        var folders = LoadFolders.For(folder, gameVersion);
        foreach (var file in LoadFolders.Files(folders, "Defs"))
            try
            {
                foreach (var def in XDocument.Load(file).Root?.Elements() ?? Enumerable.Empty<XElement>())
                    if (def.Element("defName")?.Value.Trim() is { Length: > 0 } n)
                    {
                        defs.Add(n);
                        if (def.Name.LocalName == "ThingDef") foreach (var p in Implied) defs.Add(p + n);
                    }
            }
            catch (Exception e) when (e is XmlException or IOException) { }
        defs.ExceptWith(keep);
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dll in folders.Select(f => Path.Combine(f, "Assemblies")).Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.dll")))
        {
            var n = Path.GetFileNameWithoutExtension(dll);
            if (n.Equals("0Harmony", StringComparison.OrdinalIgnoreCase) || n.Equals("0MultiplayerAPI", StringComparison.OrdinalIgnoreCase)) continue;
            if (DllScanCache.Get(dll) is { } scan) classes.UnionWith(scan.Types.Where(t => t.Contains('.') && !t.Contains('<')));
        }
        return new RemovedMod(id, name, defs, classes);
    }

    /// <summary>Def names the given (active) mods define, read from their Defs, for <see cref="Read"/>'s keep set.</summary>
    public static HashSet<string> DefNames(IEnumerable<string> folders, string? gameVersion)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in folders)
            foreach (var file in LoadFolders.Files(LoadFolders.For(folder, gameVersion), "Defs"))
                try
                {
                    foreach (var def in XDocument.Load(file).Root?.Elements() ?? Enumerable.Empty<XElement>())
                        if (def.Element("defName")?.Value.Trim() is { Length: > 0 } n) set.Add(n);
                }
                catch (Exception e) when (e is XmlException or IOException) { }
        return set;
    }

    /// <summary>What cleaning <paramref name="mods"/> out of the save would remove, without changing it.</summary>
    public static List<SaveLeftover> Plan(string savePath, IReadOnlyList<RemovedMod> mods)
    {
        var (doc, _) = Load(savePath);
        return Sweep(doc, mods, remove: false);
    }

    /// <summary>
    /// Removes what <paramref name="mods"/> left in the save and takes them out of its mod list, after copying the save
    /// into <paramref name="backupDir"/>. Returns what was removed and the copy's path.
    /// </summary>
    public static (List<SaveLeftover> Removed, string Backup) Clean(string savePath, IReadOnlyList<RemovedMod> mods, string backupDir, DateTime? now = null)
    {
        Directory.CreateDirectory(backupDir);
        var backup = Path.Combine(backupDir, $"{Path.GetFileNameWithoutExtension(savePath)} {(now ?? DateTime.Now):yyyy-MM-dd HHmmss} before cleaning{Path.GetExtension(savePath)}");
        File.Copy(savePath, backup, overwrite: true);
        var (doc, gzip) = Load(savePath);
        var removed = Sweep(doc, mods, remove: true);
        DropFromModList(doc, mods.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var tmp = savePath + ".cleaning";
        using (var file = File.Create(tmp))
        using (Stream output = gzip ? new GZipStream(file, CompressionLevel.Optimal) : file)
        using (var w = XmlWriter.Create(output, new XmlWriterSettings { Indent = true, IndentChars = "\t", Encoding = new System.Text.UTF8Encoding(false) }))
            doc.Save(w);
        File.Move(tmp, savePath, overwrite: true);
        return (removed, backup);
    }

    static (XDocument Doc, bool Gzip) Load(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        var head = new byte[2];
        var gzip = file.Read(head, 0, 2) == 2 && head[0] == 0x1F && head[1] == 0x8B;
        file.Position = 0;
        using Stream input = gzip ? new GZipStream(file, CompressionMode.Decompress) : file;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var r = XmlReader.Create(input, settings);
        return (XDocument.Load(r), gzip);
    }

    /// <summary>Finds (and with <paramref name="remove"/>, removes) what the mods left, grouped by def or class.</summary>
    static List<SaveLeftover> Sweep(XDocument doc, IReadOnlyList<RemovedMod> mods, bool remove)
    {
        var defs = mods.SelectMany(m => m.DefNames).ToHashSet(StringComparer.Ordinal);
        var classes = mods.SelectMany(m => m.Classes).ToHashSet(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var doomed = new List<XElement>();
        var going = new HashSet<XElement>(ReferenceEqualityComparer.Instance);
        var root = doc.Root;
        if (root == null) return new();
        foreach (var e in root.Descendants())
        {
            if (e.Parent == root || InMeta(e, root)) continue; // the header is handled on its own
            string? what = null;
            if (e.Attribute("Class")?.Value.Trim() is { } cls && classes.Contains(cls)) what = "Class " + cls;
            else if (e.Element("def")?.Value.Trim() is { } d && defs.Contains(d)) what = $"{Label(e)} of {d}";
            else if (e.Name.LocalName == "li" && !e.HasElements && !e.HasAttributes && defs.Contains(e.Value.Trim()) && e.Value.Trim().Length > 3) what = "List entry " + e.Value.Trim();
            if (what == null) continue;
            if (going.Count > 0 && e.Ancestors().Any(going.Contains)) continue; // inside one already going
            doomed.Add(e);
            going.Add(e);
            counts[what] = counts.GetValueOrDefault(what) + 1;
        }
        if (remove) foreach (var e in doomed) e.Remove();
        return counts.Select(kv => new SaveLeftover(kv.Key, kv.Value)).OrderByDescending(l => l.Count).ThenBy(l => l.What, StringComparer.Ordinal).ToList();
    }

    static bool InMeta(XElement e, XElement root)
    {
        var top = e;
        while (top.Parent != null && top.Parent != root) top = top.Parent;
        return top.Name.LocalName == "meta";
    }

    static string Label(XElement e) => e.Name.LocalName switch
    {
        "thing" => "Thing",
        "li" when e.Parent?.Name.LocalName == "hediffs" => "Hediff",
        "li" when e.Parent?.Name.LocalName == "worldObjects" => "World object",
        "li" => "Entry",
        var n => char.ToUpperInvariant(n[0]) + n[1..],
    };

    /// <summary>Takes the mods out of the save's &lt;meta&gt; lists (modIds, modSteamIds and modNames go by position).</summary>
    static void DropFromModList(XDocument doc, IReadOnlySet<string> ids)
    {
        var meta = doc.Root?.Element("meta");
        var idList = meta?.Element("modIds")?.Elements("li").ToList();
        if (meta == null || idList == null) return;
        var lists = new[] { "modSteamIds", "modNames" }.Select(n => meta.Element(n)?.Elements("li").ToList()).ToList();
        for (var i = idList.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(idList[i].Value.Trim())) continue;
            idList[i].Remove();
            foreach (var l in lists) if (l != null && i < l.Count) l[i].Remove();
        }
    }
}
