namespace SteamCmdHelper.DropPod;

/// <summary>What the filter can look at for one row of the Drop Pod's mod list.</summary>
/// <param name="Cells">The row's texts (name, author, package id, source, versions...), for plain words.</param>
public sealed record ModFilterRow(ModManifest? Mod, IReadOnlyList<string> Cells, bool Active, bool HasProblem, string Tag, string Note);

/// <summary>
/// The Drop Pod's search box: plain words match any column (all words must match), and a few keys narrow it down:
/// <c>tag:</c> (your colour tag), <c>author:</c>, <c>source:</c> (workshop, local, game), <c>version:</c> (a supported
/// game version), <c>active:</c> and <c>problem:</c> (yes or no), <c>note:</c>. A word starting with "-" leaves
/// out what it matches. Quotes keep a phrase together: <c>author:"Oskar Potocki"</c>.
/// </summary>
public sealed class ModFilter
{
    readonly List<(string Key, string Value, bool Not)> _terms = new();

    public static readonly string[] Keys = { "tag", "author", "source", "version", "active", "problem", "note", "id", "name" };

    public bool IsEmpty => _terms.Count == 0;

    public ModFilter(string query)
    {
        foreach (var raw in Split(query))
        {
            var not = raw.Length > 1 && raw[0] == '-';
            var word = not ? raw[1..] : raw;
            var colon = word.IndexOf(':');
            if (colon > 0 && Keys.Contains(word[..colon].ToLowerInvariant()))
                _terms.Add((word[..colon].ToLowerInvariant(), word[(colon + 1)..].Trim('"'), not));
            else if (word.Trim('"').Length > 0) _terms.Add(("", word.Trim('"'), not));
        }
    }

    /// <summary>Words, with "quoted phrases" (also after a key) kept whole.</summary>
    static IEnumerable<string> Split(string q)
    {
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in q)
        {
            if (c == '"') { quoted = !quoted; cur.Append(c); }
            else if (char.IsWhiteSpace(c) && !quoted) { if (cur.Length > 0) yield return cur.ToString(); cur.Clear(); }
            else cur.Append(c);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    public bool Matches(ModFilterRow row) => _terms.All(t => Term(t.Key, t.Value, row) != t.Not);

    static bool Has(string? text, string value) => text != null && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    static bool Yes(string value) => value.Length == 0 || value.StartsWith('y') || value.StartsWith('Y') || value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);

    static bool Term(string key, string value, ModFilterRow r) => key switch
    {
        "tag" => Has(r.Tag, value),
        "author" => r.Mod?.Authors.Any(a => Has(a, value)) == true,
        "source" => r.Mod != null && (value.ToLowerInvariant() switch
        {
            var v when "workshop".StartsWith(v) || v == "steam" => r.Mod.Source == ModSource.Workshop,
            var v when "local".StartsWith(v) || "mods".StartsWith(v) => r.Mod.Source == ModSource.Local,
            var v when "game".StartsWith(v) || "official".StartsWith(v) || v == "dlc" => r.Mod.Source == ModSource.Official,
            _ => false,
        }),
        "version" => r.Mod?.SupportedVersions.Any(v => GameVersion.Short(v) == GameVersion.Short(value) || v.StartsWith(value, StringComparison.Ordinal)) == true,
        "active" => r.Active == Yes(value),
        "problem" => r.HasProblem == Yes(value),
        "note" => value.Length == 0 ? r.Note.Length > 0 : Has(r.Note, value),
        "id" => Has(r.Mod?.Id, value),
        "name" => Has(r.Mod?.DisplayName ?? r.Cells.FirstOrDefault(), value),
        _ => r.Cells.Any(c => Has(c, value)) || Has(r.Tag, value) || Has(r.Note, value),
    };
}
