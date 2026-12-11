using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SteamCmdHelper;

/// <summary>A text players read: a Keyed text ("MyMod_Setting") or a def's field ("ThingDef" + "MyBench.label").</summary>
public sealed record TranslationKey(string Kind, string DefType, string Key, string English)
{
    public const string Keyed = "Keyed", Injected = "DefInjected";
    public string Id => Kind == Keyed ? Key : DefType + "/" + Key;
}

/// <summary>How far one language is, against English.</summary>
/// <param name="Stubbed">Texts that are only in a stub file (_Untranslated.xml), still in English.</param>
public sealed record LanguageCoverage(string Language, int Translated, int Stubbed, int Total, IReadOnlyList<TranslationKey> Missing)
{
    public int Percent => Total == 0 ? 100 : Translated * 100 / Total;
}

/// <summary>
/// The Launch Pad's translation kit for a mod: what each language has of the English texts (Keyed and the defs' own
/// labels and descriptions), stub files that fill the gaps with English to translate, and a CSV sheet a translator can
/// fill in and send back. Works on the mod's root Languages folder, where the stubs and imports go.
/// </summary>
public static class TranslationKit
{
    /// <summary>The stub file name: what it holds counts as not yet translated.</summary>
    public const string StubFile = "_Untranslated.xml";

    /// <summary>Def fields players see, which RimWorld lets a DefInjected file replace.</summary>
    static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "label", "labelShort", "description", "descriptionHyperlinks", "jobString", "reportString", "verb", "gerund", "labelNoun",
        "gerundLabel", "pawnLabel", "pawnsPlural", "labelPlural", "labelMale", "labelFemale", "labelMalePlural", "labelFemalePlural",
        "title", "titleShort", "titleFemale", "titleShortFemale", "baseDesc", "letterLabel", "letterText", "deathMessage", "skillLabel",
        "fixedName", "customLabel", "beginLetter", "beginLetterLabel", "endMessage", "successMessage", "approachOrderString",
        "approachingReportString", "arrivalTextEnemy", "arrivalTextFriendly", "leaderTitle", "recoveryMessage", "inspectLine",
        "labelNounPretty", "ingestCommandString", "ingestReportString", "useLabel", "chargeNoun", "rejectInputMessage",
    };

    /// <summary>Folder names RimWorld ships, for adding a language the mod doesn't have yet.</summary>
    public static readonly string[] KnownLanguages =
    {
        "ChineseSimplified (简体中文)", "ChineseTraditional (繁體中文)", "Czech (Čeština)", "Danish (Dansk)", "Dutch (Nederlands)",
        "Estonian (Eesti)", "Finnish (Suomi)", "French (Français)", "German (Deutsch)", "Hungarian (Magyar)", "Italian (Italiano)",
        "Japanese (日本語)", "Korean (한국어)", "Norwegian (Norsk Bokmål)", "Polish (Polski)", "Portuguese (Português)",
        "PortugueseBrazilian (Português Brasileiro)", "Romanian (Română)", "Russian (Русский)", "Slovak (Slovenčina)",
        "Spanish (Español(Castellano))", "SpanishLatin (Español(Latinoamérica))", "Swedish (Svenska)", "Turkish (Türkçe)",
        "Ukrainian (Українська)",
    };

    static readonly Regex VersionFolder = new(@"^\d+\.\d+$");

    public static string LanguagesDir(string modDir) => Path.Combine(modDir, "Languages");

    /// <summary>Every English text of the mod: Keyed texts from English/Keyed, and the player-facing fields of its defs.</summary>
    public static List<TranslationKey> English(string modDir)
    {
        var keys = new Dictionary<string, TranslationKey>(StringComparer.Ordinal);
        foreach (var langs in LanguageRoots(modDir))
            if (Directory.GetDirectories(langs).FirstOrDefault(d => Path.GetFileName(d).StartsWith("English", StringComparison.OrdinalIgnoreCase)) is { } en)
                foreach (var (key, text) in Entries(Path.Combine(en, "Keyed")))
                    keys.TryAdd(TranslationKey.Keyed + key, new TranslationKey(TranslationKey.Keyed, "", key, text));
        foreach (var file in DefFiles(modDir))
        {
            XElement? root;
            try { root = XDocument.Load(file).Root; }
            catch (XmlException) { continue; }
            foreach (var def in root?.Elements() ?? Enumerable.Empty<XElement>())
            {
                if (def.Element("defName")?.Value.Trim() is not { Length: > 0 } name) continue;
                if (string.Equals((string?)def.Attribute("Abstract"), "True", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var field in def.Elements().Where(e => Fields.Contains(e.Name.LocalName) && !e.HasElements && e.Value.Trim().Length > 0))
                {
                    var key = new TranslationKey(TranslationKey.Injected, def.Name.LocalName, $"{name}.{field.Name.LocalName}", field.Value.Trim());
                    keys.TryAdd(key.Id, key);
                }
            }
        }
        return keys.Values.OrderBy(k => k.Kind, StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The language folders the mod's root Languages folder has, English left out.</summary>
    public static List<string> Languages(string modDir)
    {
        var dir = LanguagesDir(modDir);
        return Directory.Exists(dir)
            ? Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>().Where(n => !n.StartsWith("English", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
    }

    /// <summary>Each language's coverage of <paramref name="english"/>.</summary>
    public static List<LanguageCoverage> Coverage(string modDir, IReadOnlyList<TranslationKey> english) =>
        Languages(modDir).Select(l => CoverageOf(modDir, l, english)).ToList();

    public static LanguageCoverage CoverageOf(string modDir, string language, IReadOnlyList<TranslationKey> english)
    {
        var (have, stubs) = Have(modDir, language);
        var missing = english.Where(k => !have.Contains(k.Id)).ToList();
        var stubbed = english.Count(k => stubs.Contains(k.Id) && !have.Contains(k.Id));
        return new LanguageCoverage(language, english.Count - missing.Count, stubbed, english.Count, missing);
    }

    /// <summary>Ids the language translates, and ids only its stub files hold.</summary>
    static (HashSet<string> Have, HashSet<string> Stubs) Have(string modDir, string language)
    {
        var have = new HashSet<string>(StringComparer.Ordinal);
        var stubs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var langs in LanguageRoots(modDir))
        {
            var dir = Path.Combine(langs, language);
            if (!Directory.Exists(dir)) continue;
            foreach (var (key, _, file) in EntriesWithFile(Path.Combine(dir, "Keyed")))
                (IsStub(file) ? stubs : have).Add(key);
            var injected = Path.Combine(dir, "DefInjected");
            if (!Directory.Exists(injected)) continue;
            foreach (var typeDir in Directory.GetDirectories(injected))
                foreach (var (key, _, file) in EntriesWithFile(typeDir))
                    (IsStub(file) ? stubs : have).Add(Path.GetFileName(typeDir) + "/" + key);
        }
        return (have, stubs);
    }

    static bool IsStub(string file) => Path.GetFileName(file).Equals(StubFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes the texts <paramref name="language"/> is missing into stub files (Keyed/_Untranslated.xml and
    /// DefInjected/&lt;DefType&gt;/_Untranslated.xml), in English for now, so the game shows English instead of a raw key
    /// until someone translates them. Returns how many texts were written.
    /// </summary>
    public static int WriteStubs(string modDir, string language, IReadOnlyList<TranslationKey> english)
    {
        var missing = CoverageOf(modDir, language, english).Missing;
        var dir = Path.Combine(LanguagesDir(modDir), language);
        foreach (var group in missing.GroupBy(k => k.Kind == TranslationKey.Keyed ? "Keyed" : Path.Combine("DefInjected", k.DefType)))
            WriteEntries(Path.Combine(dir, group.Key, StubFile), group.Select(k => (k.Key, k.English)), stub: true);
        return missing.Count;
    }

    // ------------------------------------------------------------ the sheet

    /// <summary>A sheet of every text for <paramref name="language"/>: kind, def type, key, English and the translation so far (blank when only a stub has it).</summary>
    public static string ExportCsv(string modDir, string language, IReadOnlyList<TranslationKey> english)
    {
        var current = Current(modDir, language);
        var sb = new StringBuilder();
        sb.Append(Csv("Language", "Kind", "DefType", "Key", "English", "Translation")).Append("\r\n");
        foreach (var k in english)
            sb.Append(Csv(language, k.Kind, k.DefType, k.Key, k.English, current.GetValueOrDefault(k.Id) ?? "")).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Reads a filled-in sheet back: each row with a translation goes where that text already is (outside a stub), or
    /// else into Imported.xml beside the stubs; it leaves the stub file. Returns how many texts were written per language.
    /// </summary>
    public static Dictionary<string, int> ImportCsv(string modDir, string csv)
    {
        var rows = ParseCsv(csv);
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (rows.Count < 2) return result;
        var head = rows[0].Select(h => h.Trim()).ToList();
        int Col(string n) => head.FindIndex(h => h.Equals(n, StringComparison.OrdinalIgnoreCase));
        var (cLang, cKind, cType, cKey, cText) = (Col("Language"), Col("Kind"), Col("DefType"), Col("Key"), Col("Translation"));
        if (cLang < 0 || cKind < 0 || cKey < 0 || cText < 0) throw new InvalidDataException("The sheet needs the columns Language, Kind, DefType, Key and Translation.");
        string Cell(List<string> r, int c) => c >= 0 && c < r.Count ? r[c] : "";
        foreach (var lang in rows.Skip(1).Where(r => Cell(r, cText).Trim().Length > 0).GroupBy(r => Cell(r, cLang).Trim(), StringComparer.OrdinalIgnoreCase))
        {
            if (lang.Key.Length == 0 || lang.Key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var dir = Path.Combine(LanguagesDir(modDir), lang.Key);
            var count = 0;
            foreach (var g in lang.GroupBy(r => Cell(r, cKind).Trim() == TranslationKey.Keyed ? "Keyed" : Path.Combine("DefInjected", Cell(r, cType).Trim())))
            {
                if (g.Key.EndsWith("DefInjected", StringComparison.Ordinal)) continue; // a def text without its def type
                var folder = Path.Combine(dir, g.Key);
                var texts = g.Select(r => (Cell(r, cKey).Trim(), Cell(r, cText))).Where(t => t.Item1.Length > 0).ToList();
                var left = UpdateInPlace(folder, texts);
                if (left.Count > 0) WriteEntries(Path.Combine(folder, "Imported.xml"), left, stub: false);
                count += texts.Count;
            }
            result[lang.Key] = count;
        }
        return result;
    }

    /// <summary>The language's current text per id, stubs left out.</summary>
    static Dictionary<string, string> Current(string modDir, string language)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.Combine(LanguagesDir(modDir), language);
        foreach (var (key, text, file) in EntriesWithFile(Path.Combine(dir, "Keyed")))
            if (!IsStub(file)) map[key] = text;
        var injected = Path.Combine(dir, "DefInjected");
        if (Directory.Exists(injected))
            foreach (var typeDir in Directory.GetDirectories(injected))
                foreach (var (key, text, file) in EntriesWithFile(typeDir))
                    if (!IsStub(file)) map[Path.GetFileName(typeDir) + "/" + key] = text;
        return map;
    }

    /// <summary>Sets the texts that already have an element in a non-stub file of <paramref name="folder"/>; returns the rest.</summary>
    static List<(string Key, string Text)> UpdateInPlace(string folder, List<(string Key, string Text)> texts)
    {
        var left = texts.ToDictionary(t => t.Key, t => t.Text, StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return left.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var file in Directory.GetFiles(folder, "*.xml").Where(f => !IsStub(f)))
        {
            XDocument doc;
            try { doc = XDocument.Load(file, LoadOptions.PreserveWhitespace); }
            catch (XmlException) { continue; }
            var changed = false;
            foreach (var e in doc.Root?.Elements() ?? Enumerable.Empty<XElement>())
                if (left.Remove(e.Name.LocalName, out var text)) { e.Value = text; changed = true; }
            if (changed) doc.Save(file);
        }
        return left.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>Adds (or replaces) the entries in a LanguageData file, making it when needed.</summary>
    static void WriteEntries(string file, IEnumerable<(string Key, string Text)> entries, bool stub)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        XDocument doc;
        try { doc = File.Exists(file) ? XDocument.Load(file) : new XDocument(new XElement("LanguageData")); }
        catch (XmlException) { doc = new XDocument(new XElement("LanguageData")); }
        var root = doc.Root!;
        if (stub && !root.Nodes().OfType<XComment>().Any())
            root.AddFirst(new XComment(" Not translated yet: these are the English texts. Translate them here or move them to another file. "));
        foreach (var (key, text) in entries)
        {
            if (!IsXmlName(key)) continue;
            if (root.Element(key) is { } e) e.Value = text;
            else root.Add(new XElement(key, text));
        }
        doc.Save(file);
    }

    static bool IsXmlName(string key)
    {
        try { XmlConvert.VerifyName(key); return true; }
        catch (XmlException) { return false; }
    }

    // ------------------------------------------------------------ reading

    /// <summary>The mod's Languages folders: the root, Common and version folders.</summary>
    static IEnumerable<string> LanguageRoots(string modDir)
    {
        if (Directory.Exists(LanguagesDir(modDir))) yield return LanguagesDir(modDir);
        string[] dirs;
        try { dirs = Directory.GetDirectories(modDir); } catch (IOException) { yield break; }
        foreach (var d in dirs.Where(d => VersionFolder.IsMatch(Path.GetFileName(d)) || Path.GetFileName(d).Equals("Common", StringComparison.OrdinalIgnoreCase)).Order())
            if (Path.Combine(d, "Languages") is var l && Directory.Exists(l)) yield return l;
    }

    /// <summary>Def files under the mod's Defs folders (root, Common and version folders).</summary>
    static IEnumerable<string> DefFiles(string modDir)
    {
        var roots = new List<string> { modDir };
        try { roots.AddRange(Directory.GetDirectories(modDir).Where(d => VersionFolder.IsMatch(Path.GetFileName(d)) || Path.GetFileName(d).Equals("Common", StringComparison.OrdinalIgnoreCase))); }
        catch (IOException) { }
        return roots.Select(r => Path.Combine(r, "Defs")).Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.xml", SearchOption.AllDirectories));
    }

    static IEnumerable<(string Key, string Text)> Entries(string folder) => EntriesWithFile(folder).Select(e => (e.Key, e.Text));

    static IEnumerable<(string Key, string Text, string File)> EntriesWithFile(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var file in Directory.GetFiles(folder, "*.xml", SearchOption.AllDirectories))
        {
            XElement? root;
            try { root = XDocument.Load(file).Root; }
            catch (Exception e) when (e is XmlException or IOException) { continue; }
            foreach (var e in root?.Elements() ?? Enumerable.Empty<XElement>())
                yield return (e.Name.LocalName, e.Value, file);
        }
    }

    // ------------------------------------------------------------ CSV

    static string Csv(params string[] cells) => string.Join(",", cells.Select(c => c.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + c.Replace("\"", "\"\"") + "\"" : c));

    /// <summary>RFC 4180 CSV: quoted cells may hold commas, quotes ("") and line breaks.</summary>
    public static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString()); cell.Clear();
                rows.Add(row); row = new List<string>();
            }
            else if (c != '﻿' || i > 0) cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
}
