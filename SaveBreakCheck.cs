using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace SteamCmdHelper;

/// <summary>Something an existing save of the mod holds that the new version can no longer read.</summary>
/// <param name="Kind">"Def", "Class" or "Saved value".</param>
public sealed record SaveBreak(string Kind, string Name, string Problem);

/// <summary>
/// Compares a mod with the version players already have (the last upload's kept package), for changes that break the
/// saves they made with it: a def removed or renamed (things made from it vanish or error on load), a class removed
/// that saves store by name (a building, comp, hediff or component), and a value <c>ExposeData</c> no longer reads
/// under its old label (it is lost on the next save). A rename looks like a removal here; RimWorld can be told about
/// renamed defs and classes with BackCompatibility, which this can't see, so it is a warning, not a stop.
/// </summary>
public static class SaveBreakCheck
{
    /// <summary>Base classes (outside the mod) whose objects a save stores by class name.</summary>
    static readonly HashSet<string> SavedBases = new(StringComparer.Ordinal)
    {
        "Verse.Thing", "Verse.ThingWithComps", "Verse.Building", "RimWorld.Building", "Verse.Pawn", "Verse.ThingComp", "Verse.HediffComp",
        "Verse.Hediff", "Verse.HediffWithComps", "Verse.MapComponent", "RimWorld.Planet.WorldComponent", "Verse.GameComponent",
        "RimWorld.Planet.WorldObject", "RimWorld.Planet.MapParent", "RimWorld.Ability", "Verse.AI.JobDriver", "Verse.AI.Group.LordJob",
        "Verse.AI.Group.LordToil", "RimWorld.Thought", "RimWorld.Thought_Memory", "RimWorld.Need", "RimWorld.Building_Storage",
        "RimWorld.Building_WorkTable", "Verse.Gene", "RimWorld.Precept", "RimWorld.Quest", "RimWorld.QuestPart", "Verse.Area",
    };

    /// <summary>The newest kept package of item <paramref name="workshopId"/>, unpacked into <paramref name="dir"/>; null when none was kept.</summary>
    public static string? UnpackLastUpload(string archiveDir, string workshopId, string dir)
    {
        if (PackageArchive.List(archiveDir, workshopId).FirstOrDefault() is not { } zip) return null;
        ZipFile.ExtractToDirectory(zip, dir);
        return dir;
    }

    /// <summary>What <paramref name="newMod"/> breaks in saves made with <paramref name="oldMod"/>; both are mod folders (or unpacked packages).</summary>
    public static List<SaveBreak> Compare(string oldMod, string newMod)
    {
        var breaks = new List<SaveBreak>();
        var versions = BuiltDllCheck.LoadSets(newMod).Select(s => s.Name).DefaultIfEmpty("").ToList();
        foreach (var v in versions)
        {
            var (before, after) = (BuiltDllCheck.SetFor(oldMod, v.Length > 0 ? v : null), BuiltDllCheck.SetFor(newMod, v.Length > 0 ? v : null));
            if (before == null || after == null) continue;
            var where = v.Length > 0 && versions.Count > 1 ? $" (RimWorld {v})" : "";

            var oldDefs = Defs(before.Xml);
            var newDefs = Defs(after.Xml);
            foreach (var d in oldDefs.Except(newDefs).Order(StringComparer.Ordinal))
                breaks.Add(new("Def", d + where, "is gone: saves with things, pawns or records made from it lose them or log errors on load"));

            var oldCode = Code(before.Dlls);
            var newCode = Code(after.Dlls);
            var named = before.Xml.SelectMany(ClassNamesIn).ToHashSet(StringComparer.Ordinal);
            foreach (var t in oldCode.Types.Keys.Except(newCode.Types.Keys).Order(StringComparer.Ordinal))
                if (named.Contains(t) || Saved(t, oldCode))
                    breaks.Add(new("Class", t + where, "is gone: saves store it by name, so what was made from it fails to load"));
            foreach (var (type, labels) in oldCode.Labels)
            {
                if (!newCode.Types.ContainsKey(type)) continue; // said above
                var now = newCode.Labels.GetValueOrDefault(type) ?? new HashSet<string>();
                foreach (var l in labels.Except(now).Order(StringComparer.Ordinal))
                    breaks.Add(new("Saved value", $"{type} \"{l}\"{where}", "is no longer read by ExposeData: what saves hold under that label is dropped" +
                        (now.Count > 0 ? $" (it now reads {string.Join(", ", now.Order(StringComparer.Ordinal).Take(6).Select(x => "\"" + x + "\""))})" : "")));
            }
        }
        return breaks.DistinctBy(b => (b.Kind, b.Name)).ToList();
    }

    /// <summary>"ThingDef/MyBench" for every non-abstract def in the files.</summary>
    static HashSet<string> Defs(IEnumerable<string> xml)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in xml.Where(f => !f.Replace('\\', '/').Contains("/Patches/", StringComparison.OrdinalIgnoreCase)))
            try
            {
                foreach (var e in XDocument.Load(f).Root?.Elements() ?? Enumerable.Empty<XElement>())
                    if (e.Element("defName")?.Value.Trim() is { Length: > 0 } name && !string.Equals((string?)e.Attribute("Abstract"), "True", StringComparison.OrdinalIgnoreCase))
                        set.Add(e.Name.LocalName + "/" + name);
            }
            catch (XmlException) { } // RimWorldLint reports broken XML
        return set;
    }

    static IEnumerable<string> ClassNamesIn(string xml)
    {
        try
        {
            return XDocument.Load(xml).Descendants().SelectMany(e =>
                (e.Attribute("Class")?.Value is { } c ? new[] { c.Trim() } : Array.Empty<string>())
                .Concat(!e.HasElements && e.Name.LocalName.EndsWith("Class", StringComparison.Ordinal) ? new[] { e.Value.Trim() } : Array.Empty<string>())).ToList();
        }
        catch (XmlException) { return Enumerable.Empty<string>(); }
    }

    sealed record CodeInfo(Dictionary<string, DllScan> Types, Dictionary<string, HashSet<string>> Labels);

    /// <summary>The DLLs' own types (compiler-made ones left out) and the labels each type's ExposeData reads and writes.</summary>
    static CodeInfo Code(IEnumerable<string> dlls)
    {
        var types = new Dictionary<string, DllScan>(StringComparer.Ordinal);
        var labels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var dll in dlls)
        {
            if (DllScanCache.Get(dll) is not { } scan) continue;
            foreach (var t in scan.Types.Where(t => !t.Contains('<') && t != "<Module>")) types[t] = scan;
            foreach (var use in scan.Uses)
            {
                if (!use.Member.Type.StartsWith("Verse.Scribe_", StringComparison.Ordinal) || use.Member.Name != "Look" || use.FirstString is not { Length: > 0 } label) continue;
                var dot = use.In.LastIndexOf('.');
                if (dot <= 0 || !use.In[(dot + 1)..].Contains("ExposeData", StringComparison.Ordinal)) continue;
                var type = use.In[..dot];
                if (!labels.TryGetValue(type, out var set)) labels[type] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(label);
            }
        }
        return new CodeInfo(types, labels);
    }

    /// <summary>True when objects of <paramref name="type"/> are saved by class name: it implements IExposable or comes from a game class that is.</summary>
    static bool Saved(string type, CodeInfo code)
    {
        for (var (t, depth) = (type, 0); t.Length > 0 && depth < 20; depth++)
        {
            if (!code.Types.TryGetValue(t, out var scan)) return SavedBases.Contains(t);
            if (scan.Interfaces.GetValueOrDefault(t)?.Contains("Verse.IExposable") == true) return true;
            t = scan.BaseTypes.GetValueOrDefault(t, "");
        }
        return false;
    }

    public static string Describe(SaveBreak b) => $"{b.Kind} {b.Name} {b.Problem}";
}
