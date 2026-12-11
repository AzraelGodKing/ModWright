using SteamCmdHelper.DropPod;
using System.IO.Compression;

namespace SteamCmdHelper;

/// <summary>
/// The Launch Pad's code and community checks of 2.3.0: the mods against the game's code (after a RimWorld update),
/// saves against the last upload, Multiplayer readiness, the translation kit and the Workshop comment inbox.
/// </summary>
public sealed partial class MainForm
{
    /// <summary>Adds the checks to the RimWorld submenu and the On Steam submenu of the mod list's menu.</summary>
    void AddCheckMenus(ToolStripMenuItem rw, ToolStripMenuItem steam)
    {
        rw.DropDownItems.Add(new ToolStripSeparator());
        rw.DropDownItems.Add("Check every mod against the game's &code...", null, async (_, _) => await CheckGameCodeAsync(null));
        rw.DropDownItems.Add("Check against &another game build...", null, async (_, _) =>
        {
            using var d = new OpenFileDialog { Title = "Pick the game's Assembly-CSharp.dll (a beta or a new version)", Filter = "Assembly-CSharp.dll|Assembly-CSharp*.dll|DLLs|*.dll" };
            if (d.ShowDialog(this) == DialogResult.OK) await CheckGameCodeAsync(d.FileName);
        });
        rw.DropDownItems.Add("Check &saves still load...", null, async (_, _) => { if (SelectedMod() is { } m) await CheckSavesAsync(m); });
        rw.DropDownItems.Add("&Multiplayer check", null, async (_, _) => { if (SelectedMod() is { } m) await MultiplayerCheckAsync(m); });
        rw.DropDownItems.Add("&Translations...", null, (_, _) => { if (SelectedMod() is { } m) ShowTranslations(m); });
        steam.DropDownItems.Add(new ToolStripSeparator());
        steam.DropDownItems.Add("Comment &inbox (all mods)...", null, async (_, _) => await ShowCommentInboxAsync());
    }

    // ------------------------------------------------------------ game update impact

    /// <summary>
    /// Checks every mod's code for the game's version against the installed game's Assembly-CSharp.dll, or against
    /// <paramref name="gameDll"/> (a beta's copy). Lists what would break: patches that lost their method or a
    /// parameter name, and game members the code calls that are gone or changed.
    /// </summary>
    async Task CheckGameCodeAsync(string? gameDll)
    {
        string? version = null;
        if (gameDll == null)
        {
            if (!await EnsureRimWorldAsync()) return;
            gameDll = GameUpdateImpact.GameDll(_dpScan!.Install.GameFolder);
            version = _dpScan.Install.Version is { } v ? GameVersion.Short(v) : null;
            if (gameDll == null) { MessageBox.Show(this, "The game's Assembly-CSharp.dll was not found under " + _dpScan.Install.GameFolder + ".", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        }
        var mods = _mods.ToList();
        Append($"Checking {mods.Count} mod{(mods.Count == 1 ? "" : "s")} against {gameDll}...");
        List<(ModInfo Mod, List<ImpactFinding> Found, string? Error)> results;
        try
        {
            results = await Task.Run(() => mods.Select(m =>
            {
                try { return (m, GameUpdateImpact.Check(m.Dir, gameDll, version), (string?)null); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { return (m, new List<ImpactFinding>(), (string?)e.Message); }
            }).ToList());
        }
        catch (InvalidDataException e) { Append(e.Message, LogKind.Error); return; }
        var broken = results.Count(r => r.Found.Count > 0);
        using var w = new ListWindow("Mods against the game's code",
            (broken == 0 ? "Nothing broke: every game method, field and Harmony patch target the mods' DLLs use is still there. "
                         : $"{broken} mod{(broken == 1 ? "" : "s")} use game code that changed. Harmony patches that lost their method or a parameter name break at load; calls to changed methods break when that code runs. ")
            + "Only the DLLs are read; patches made in code at run time and reflection are not seen. Checked against " + gameDll,
            new[] { ("Mod", 170), ("DLL", 140), ("Kind", 110), ("Game code", 280), ("What changed", 420) }, detailsOf: o => o is (ModInfo m, ImpactFinding f) ? $"{m.Name}: {f.What} {f.Target}\n{f.Problem}" : "");
        foreach (var (m, found, error) in results.OrderByDescending(r => r.Found.Count))
        {
            if (error != null) w.AddRow(null, Tone.Muted, m.Name, "", "", "", "Could not read: " + error);
            foreach (var f in found) w.AddRow((m, f), f.What == "Harmony patch" ? Tone.Error : Tone.Warn, m.Name, f.Dll, f.What, f.Target, f.Problem);
        }
        w.AddButton("&Copy the list", () => Copy(string.Join(Environment.NewLine, results.SelectMany(r => r.Found.Select(f => $"{r.Mod.Name}\t{f.Dll}\t{f.What}\t{f.Target}\t{f.Problem}"))), "findings"));
        w.AddClose();
        Append(broken == 0 ? "No mod uses game code that changed." : $"{broken} mod{(broken == 1 ? "" : "s")} use game code that changed: {string.Join(", ", results.Where(r => r.Found.Count > 0).Select(r => r.Mod.Name))}.", broken == 0 ? LogKind.Ok : LogKind.Warn);
        w.ShowDialog(this);
    }

    // ------------------------------------------------------------ saves

    /// <summary>Compares the mod with its last kept upload (or a folder or zip picked by hand) for changes that break players' saves.</summary>
    async Task CheckSavesAsync(ModInfo m)
    {
        var kept = m.OnSteam ? PackageArchive.List(PackageArchive.DefaultDir, m.WorkshopId!).FirstOrDefault() : null;
        var baseline = kept;
        if (baseline == null)
        {
            if (MessageBox.Show(this, $"No copy of {m.Name}'s last upload is kept (Options > Uploading > Keep a zip of each upload). Pick the version players have: a zip of it, or its folder?",
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            using var d = new OpenFileDialog { Title = "The version players have (a zip; cancel to pick a folder)", Filter = "Zip|*.zip" };
            if (d.ShowDialog(this) == DialogResult.OK) baseline = d.FileName;
            else
            {
                using var fd = new FolderBrowserDialog { Description = "The folder of the version players have" };
                if (fd.ShowDialog(this) != DialogResult.OK) return;
                baseline = fd.SelectedPath;
            }
        }
        var temp = Path.Combine(Path.GetTempPath(), "modwright_saves_" + Guid.NewGuid().ToString("N")[..8]);
        List<SaveBreak> breaks;
        try
        {
            breaks = await Task.Run(() =>
            {
                var old = baseline;
                if (File.Exists(baseline)) { ZipFile.ExtractToDirectory(baseline, temp); old = temp; }
                return SaveBreakCheck.Compare(old, m.Dir);
            });
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Append($"{m.Name}: could not compare: {e.Message}", LogKind.Error); return; }
        finally { try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { } }
        using var w = new ListWindow($"Saves of {m.Name}",
            (breaks.Count == 0 ? "Saves made with the version players have should still load: no def, saved class or saved value is gone. "
                               : $"{breaks.Count} change{(breaks.Count == 1 ? "" : "s")} since the version players have can break their saves. A rename looks like a removal here; "
                                 + "if you renamed something on purpose, a BackCompatibility entry lets old saves find the new name. ")
            + "Compared with " + (kept != null ? "the last upload's kept package, " : "") + baseline,
            new[] { ("Kind", 110), ("Name", 330), ("What breaks", 520) });
        foreach (var b in breaks) w.AddRow(b, b.Kind == "Saved value" ? Tone.Warn : Tone.Error, b.Kind, b.Name, b.Problem);
        w.AddClose();
        w.ShowDialog(this);
    }

    // ------------------------------------------------------------ Multiplayer

    async Task MultiplayerCheckAsync(ModInfo m)
    {
        var version = _dpScan?.Install.Version is { } v ? GameVersion.Short(v) : null;
        var report = await Task.Run(() => MultiplayerCheck.Check(m.Dir, version));
        Append($"{m.Name}: Multiplayer check", LogKind.Note);
        foreach (var line in MultiplayerCheck.Describe(report)) Append("  " + line, report.Findings.Count == 0 ? LogKind.Plain : LogKind.Warn);
        Append("  A static check: it points at code to look at, it can't tell a harmless random colour from a random outcome.", LogKind.Plain);
    }

    // ------------------------------------------------------------ translations

    void ShowTranslations(ModInfo m)
    {
        var english = TranslationKit.English(m.Dir);
        using var w = new ListWindow($"Translations of {m.Name}", "", new[] { ("Language", 260), ("Translated", 110), ("Still English (stubs)", 150), ("Missing", 90) },
            detailsOf: o => o is LanguageCoverage c ? (c.Missing.Count == 0 ? "Nothing missing." : "Missing:\n" + string.Join("\n", c.Missing.Take(300).Select(k => $"{k.Id}: {k.English}")) + (c.Missing.Count > 300 ? "\n..." : "")) : "");
        void Fill()
        {
            w.Clear();
            var coverage = TranslationKit.Coverage(m.Dir, english);
            w.Intro = english.Count == 0
                ? "The mod has no English texts to translate: no Languages/English/Keyed files and no labels or descriptions in its Defs."
                : $"{english.Count} English texts ({english.Count(k => k.Kind == TranslationKey.Keyed)} Keyed, {english.Count(k => k.Kind != TranslationKey.Keyed)} from the Defs). " +
                  "Fill gaps writes the missing ones in English to _Untranslated.xml, so players see English instead of a raw key until someone translates them. " +
                  "Export a sheet (CSV) for a translator and import it back when it is done.";
            foreach (var c in coverage)
                w.AddRow(c, c.Missing.Count > 0 ? Tone.Warn : c.Stubbed > 0 ? Tone.Muted : Tone.Ok, c.Language, $"{c.Translated - c.Stubbed} of {c.Total} ({(c.Total == 0 ? 100 : (c.Translated - c.Stubbed) * 100 / c.Total)}%)",
                    c.Stubbed.ToString(), c.Missing.Count.ToString());
        }
        Fill();
        w.AddButton("&Fill gaps", () =>
        {
            if (w.Selected is not LanguageCoverage c) return;
            var n = TranslationKit.WriteStubs(m.Dir, c.Language, english);
            Append($"{m.Name}: wrote {n} English text{(n == 1 ? "" : "s")} to translate into {c.Language}'s _Untranslated.xml files.", LogKind.Ok);
            Fill();
        }, needsRow: true);
        w.AddButton("&Add a language...", () =>
        {
            var have = TranslationKit.Languages(m.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var pick = new ListWindow("Add a language", "Pick the language to start. Its folder is made with every text in English to translate.", new[] { ("Language", 320) }, size: new Size(420, 520));
            foreach (var l in TranslationKit.KnownLanguages.Where(l => !have.Contains(l))) pick.AddRow(l, Tone.Normal, l);
            string? chosen = null;
            pick.AddButton("&Add", () => { chosen = pick.Selected as string; pick.Close(); }, needsRow: true, primary: true);
            pick.DoubleClicked = o => { chosen = o as string; pick.Close(); };
            pick.AddClose("Cancel");
            pick.ShowDialog(w);
            if (chosen == null) return;
            TranslationKit.WriteStubs(m.Dir, chosen, english);
            Fill();
        });
        w.AddButton("&Export a sheet...", () =>
        {
            if (w.Selected is not LanguageCoverage c) return;
            using var d = new SaveFileDialog { Title = "Save the translation sheet", Filter = "CSV (Excel, Google Sheets)|*.csv", FileName = $"{m.Folder} {c.Language.Split(' ')[0]}.csv" };
            if (d.ShowDialog(w) != DialogResult.OK) return;
            File.WriteAllText(d.FileName, TranslationKit.ExportCsv(m.Dir, c.Language, english), new System.Text.UTF8Encoding(true));
            Append($"{m.Name}: saved the {c.Language} sheet to {d.FileName}.", LogKind.Ok);
        }, needsRow: true);
        w.AddButton("&Import a sheet...", () =>
        {
            using var d = new OpenFileDialog { Title = "Open a filled-in translation sheet", Filter = "CSV|*.csv" };
            if (d.ShowDialog(w) != DialogResult.OK) return;
            try
            {
                var done = TranslationKit.ImportCsv(m.Dir, File.ReadAllText(d.FileName));
                Append(done.Count == 0 ? $"{m.Name}: the sheet had no translations." : $"{m.Name}: imported {string.Join(", ", done.Select(kv => $"{kv.Value} texts into {kv.Key}"))}.", LogKind.Ok);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { MessageBox.Show(w, e.Message, w.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            Fill();
        });
        w.AddButton("&Open the Languages folder", () => { Directory.CreateDirectory(TranslationKit.LanguagesDir(m.Dir)); OpenPath(TranslationKit.LanguagesDir(m.Dir)); });
        w.AddClose();
        w.ShowDialog(this);
    }

    // ------------------------------------------------------------ comment inbox

    /// <summary>Reads the newest comments on every uploaded mod and lists them, those that sound like a bug report first.</summary>
    async Task ShowCommentInboxAsync()
    {
        var mods = _mods.Where(m => m.OnSteam).ToList();
        if (mods.Count == 0) { MessageBox.Show(this, "None of the mods is on the Workshop yet.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        Append($"Reading the comments on {mods.Count} Workshop item{(mods.Count == 1 ? "" : "s")}...");
        var all = new List<(ModInfo Mod, WorkshopComment Comment)>();
        var failed = new List<string>();
        string? owner = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        foreach (var m in mods)
        {
            try
            {
                // Every item has the same owner (you), so the page is only read until it's known.
                owner ??= await WorkshopComments.OwnerAsync(m.WorkshopId!, cts.Token);
                if (owner == null) { failed.Add(m.Name); continue; }
                all.AddRange((await WorkshopComments.FetchAsync(m.WorkshopId!, owner, 50, cts.Token)).Select(c => (m, c)));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { failed.Add(m.Name); }
        }
        var handled = WorkshopComments.Handled();
        var showHandled = false;
        using var w = new ListWindow("Comment inbox", "", new[] { ("", 26), ("Mod", 170), ("From", 130), ("When", 120), ("Comment", 560) }, checkBoxes: true,
            detailsOf: o => o is (ModInfo m, WorkshopComment c) ? $"{c.Author} on {m.Name}, {c.Posted:g}:\n\n{c.Text}" : "", size: new Size(1080, 620));
        void Fill()
        {
            w.Clear();
            var shown = all.Where(x => showHandled || !handled.Contains(x.Comment.Id))
                .OrderByDescending(x => x.Comment.Flagged && !handled.Contains(x.Comment.Id)).ThenByDescending(x => x.Comment.Posted).ToList();
            var open = all.Count(x => !handled.Contains(x.Comment.Id));
            var flagged = all.Count(x => x.Comment.Flagged && !handled.Contains(x.Comment.Id));
            w.Intro = $"{open} comment{(open == 1 ? "" : "s")} not handled yet, {flagged} of them sound like a bug report (flagged ⚑, at the top). " +
                      "Tick comments and press Mark handled to file them away. The newest 50 comments of each item are read." +
                      (failed.Count > 0 ? $" Could not read: {string.Join(", ", failed)}." : "");
            foreach (var (m, c) in shown)
            {
                var done = handled.Contains(c.Id);
                w.AddRow((m, c), done ? Tone.Muted : c.Flagged ? Tone.Warn : Tone.Normal, c.Flagged ? "⚑" : "", m.Name, c.Author, c.Posted == DateTime.MinValue ? "" : c.Posted.ToString("d MMM HH:mm"),
                    c.Text.Replace('\n', ' '));
            }
        }
        Fill();
        IEnumerable<string> Picked() => w.Ticked.OfType<(ModInfo, WorkshopComment)>().Select(x => x.Item2.Id).Concat(w.Selected is (ModInfo, WorkshopComment s) && w.Ticked.Count == 0 ? new[] { s.Id } : Array.Empty<string>());
        w.AddButton("&Mark handled", () => { var ids = Picked().ToList(); WorkshopComments.SetHandled(ids, true); handled.UnionWith(ids); Fill(); }, needsRow: true, primary: true);
        w.AddButton("Mark &not handled", () => { var ids = Picked().ToList(); WorkshopComments.SetHandled(ids, false); handled.ExceptWith(ids); Fill(); }, needsRow: true);
        w.AddButton("&Reply on Steam", () => { if (w.Selected is (ModInfo, WorkshopComment c)) OpenUrl(WorkshopComments.Link(c)); }, needsRow: true);
        w.AddButton("Show &handled too", () => { showHandled = !showHandled; Fill(); });
        w.AddClose();
        Append($"Comment inbox: {all.Count(x => !handled.Contains(x.Comment.Id))} not handled, {all.Count(x => x.Comment.Flagged && !handled.Contains(x.Comment.Id))} flagged.", LogKind.Note);
        w.ShowDialog(this);
    }
}
