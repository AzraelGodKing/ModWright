using System.Diagnostics;
using SteamCmdHelper.DropPod;
using SteamCmdHelper.DropPod.RimWorld;

namespace SteamCmdHelper;

/// <summary>The Drop Pod's tools of 2.3.0: the def explorer, the save cleaner, the mod settings manager and the live log watch.</summary>
public sealed partial class MainForm
{
    // ------------------------------------------------------------ def explorer

    void ShowDefExplorer()
    {
        if (_dpScan is not { } scan) return;
        var byId = scan.ById();
        var mods = _dpActive.Where(byId.ContainsKey).Select(k => byId[k]).ToList();
        string Name(string key) => byId.TryGetValue(key, out var m) ? m.DisplayName : key;
        using var f = new DefExplorerForm(ct => XmlPatchSim.Explore(XmlMods(mods), scan.Install.Version, ct), Name);
        f.ShowDialog(this);
    }

    // ------------------------------------------------------------ save cleaner

    /// <summary>
    /// Picks a save, then the mods it was played with that are no longer active, and removes what they left in it
    /// (after a backup), so it loads without their errors.
    /// </summary>
    async Task CleanSaveAsync()
    {
        if (_dpScan is not { } scan || _dpUsual == null) return;
        var saves = await Task.Run(() => Saves.List(_dpGame, scan.Install));
        if (saves.Count == 0) { ShowDropPodGame("There are no saves to clean."); return; }
        var byId = scan.ById();
        var diffs = saves.ToDictionary(s => s.Path, s => Saves.Compare(s, _dpActive, scan, _dpGame));

        using var pickSave = new ListWindow("Clean a save", "Pick the save to clean. It lists the mods each save was played with that are not active now.",
            new[] { ("Save", 260), ("Saved", 130), ("Mods no longer active", 520) });
        foreach (var s in saves.OrderByDescending(s => s.Modified))
        {
            var gone = diffs[s.Path].Inactive.Concat(diffs[s.Path].Missing).ToList();
            pickSave.AddRow(s, gone.Count > 0 ? Tone.Normal : Tone.Muted, s.Name, s.Modified.ToString("g"), gone.Count == 0 ? "(none)" : string.Join(", ", gone.Select(e => e.Name ?? e.Id)));
        }
        SaveInfo? save = null;
        pickSave.AddButton("&Next", () => { save = pickSave.Selected as SaveInfo; pickSave.Close(); }, needsRow: true, primary: true);
        pickSave.DoubleClicked = o => { save = o as SaveInfo; pickSave.Close(); };
        pickSave.AddClose("Cancel");
        pickSave.ShowDialog(this);
        if (save == null) return;

        var (installed, notInstalled) = (diffs[save.Path].Inactive, diffs[save.Path].Missing);
        if (installed.Count + notInstalled.Count == 0) { ShowDropPodGame($"Every mod {save.Name} was played with is active, so there is nothing to clean."); return; }
        ShowDropPodGame("Reading what the mods bring...");
        var version = scan.Install.Version;
        var removed = await Task.Run(() =>
        {
            var keep = SaveCleaner.DefNames(_dpActive.Where(byId.ContainsKey).Select(k => byId[k].Folder), version);
            return installed.Select(e => (e.Id, Mod: byId[_dpGame.ActiveKey(e.Id)])).Select(x => SaveCleaner.Read(x.Id, x.Mod.DisplayName, x.Mod.Folder, version, keep)).ToList();
        });
        ShowDropPodGame(null);

        using var pickMods = new ListWindow($"Clean {save.Name}",
            "Tick the mods to clean out of the save. Their things, hediffs, components and list entries are removed, and they leave the save's mod list." +
            (notInstalled.Count > 0 ? $" Not installed, so what they left can't be known: {string.Join(", ", notInstalled.Select(e => e.Name ?? e.Id))}." : ""),
            new[] { ("Mod", 300), ("Defs", 80), ("Classes", 80) }, checkBoxes: true);
        foreach (var m in removed) pickMods.AddRow(m, Tone.Normal, m.Name, m.DefNames.Count.ToString(), m.Classes.Count.ToString()).Checked = true;
        var go = false;
        pickMods.AddButton("&Look", () => { go = true; pickMods.Close(); }, needsRow: true, primary: true);
        pickMods.AddClose("Cancel");
        pickMods.ShowDialog(this);
        var picked = pickMods.Ticked.OfType<RemovedMod>().ToList();
        if (!go || picked.Count == 0) return;

        ShowDropPodGame($"Reading {save.Name}...");
        List<SaveLeftover> plan;
        try { plan = await Task.Run(() => SaveCleaner.Plan(save.Path, picked)); }
        catch (Exception e) when (e is IOException or System.Xml.XmlException or InvalidDataException or UnauthorizedAccessException) { ShowDropPodGame($"Could not read {save.Name}: {e.Message}"); return; }
        ShowDropPodGame(null);
        var total = plan.Sum(p => p.Count);
        using var confirm = new ListWindow($"Clean {save.Name}",
            (total == 0 ? "The save holds nothing of these mods; cleaning only takes them out of its mod list. " : $"{total} thing{(total == 1 ? "" : "s")} will be removed. ")
            + "A copy of the save is kept first (Tools > Open the save backups). Close RimWorld before cleaning.",
            new[] { ("What", 520), ("How many", 90) });
        foreach (var p in plan) confirm.AddRow(p, Tone.Normal, p.What, p.Count.ToString());
        var clean = false;
        confirm.AddButton("&Clean the save", () => { clean = true; confirm.Close(); }, primary: true);
        confirm.AddClose("Cancel");
        confirm.ShowDialog(this);
        if (!clean) return;
        if (GameRunning() != null) { ShowDropPodGame($"Close {_dpGame.Name} first, then clean the save."); return; }
        try
        {
            var (done, backup) = await Task.Run(() => SaveCleaner.Clean(save.Path, picked, SaveBackupFolder));
            ShowDropPodGame($"Cleaned {save.Name}: removed {done.Sum(d => d.Count)} thing{(done.Sum(d => d.Count) == 1 ? "" : "s")} and {picked.Count} mod{(picked.Count == 1 ? "" : "s")} from its list. The old copy is {Path.GetFileName(backup)}.");
        }
        catch (Exception e) when (e is IOException or System.Xml.XmlException or InvalidDataException or UnauthorizedAccessException) { ShowDropPodGame($"Could not clean {save.Name}: {e.Message}. The save was not changed."); }
    }

    // ------------------------------------------------------------ mod settings

    /// <summary>Every mod's settings file of the picked instance (or the normal game): view, compare with another setup, reset, copy.</summary>
    void ShowModSettings()
    {
        if (_dpScan is not { } scan || _dpUsual is not { } usual) return;
        var data = scan.Install.DataFolder;
        var here = _dpInst?.Name ?? "the normal game";
        var byFolder = scan.Mods.GroupBy(m => m.FolderName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var others = new List<(string Name, string Data)>();
        if (_dpInst != null) others.Add(("the normal game", usual.DataFolder));
        others.AddRange(DropPodInstances.All(_dpGame.AppId).Where(i => i.Name != _dpInst?.Name).Select(i => (i.Name, i.DataFolder)));

        string Show(object? o)
        {
            if (o is not string file) return "";
            try { return File.ReadAllText(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
        }
        using var w = new ListWindow($"Mod settings of {here}", "", new[] { ("Mod", 260), ("File", 300), ("Changed", 130), ("Size", 70) }, checkBoxes: true, detailsOf: Show, size: new Size(940, 620));
        void Fill()
        {
            w.Clear();
            var files = ModSettings.Files(data).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            w.Intro = $"{files.Count} mod settings file{(files.Count == 1 ? "" : "s")} in {Path.Combine(data, "Config")}. Reset sends a file to the Recycle Bin, so the mod starts from its defaults; " +
                      "copying keeps a backup of any file it replaces.";
            foreach (var f in files)
            {
                var folder = ModSettings.FolderOf(Path.GetFileName(f)) ?? "";
                var mod = byFolder.GetValueOrDefault(folder);
                var fi = new FileInfo(f);
                w.AddRow(f, mod == null ? Tone.Muted : Tone.Normal, mod?.DisplayName ?? folder + " (not installed)", Path.GetFileName(f), fi.LastWriteTime.ToString("g"), Hangar.Size(fi.Length));
            }
        }
        Fill();
        List<string> Picked() => w.Ticked.OfType<string>().DefaultIfEmpty(w.Selected as string).OfType<string>().ToList();
        (string Name, string Data)? PickSetup(string title)
        {
            if (others.Count == 0) { MessageBox.Show(w, "There is no other instance. Make one with New... beside the instance box.", w.Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return null; }
            using var pick = new ListWindow(title, "Pick the other setup.", new[] { ("Setup", 320) }, size: new Size(420, 400));
            foreach (var o in others) pick.AddRow(o, Tone.Normal, o.Name);
            (string, string)? chosen = null;
            pick.AddButton("&OK", () => { chosen = pick.Selected as (string, string)?; pick.Close(); }, needsRow: true, primary: true);
            pick.DoubleClicked = o => { chosen = o as (string, string)?; pick.Close(); };
            pick.AddClose("Cancel");
            pick.ShowDialog(w);
            return chosen;
        }
        w.AddButton("Co&mpare with...", () =>
        {
            if (w.Selected is not string file || PickSetup("Compare with") is not { } other) return;
            var theirs = Path.Combine(other.Data, "Config", Path.GetFileName(file));
            using var view = new ListWindow($"{Path.GetFileName(file)}: {here} and {other.Name}", "", new[] { ("Line", 760) }, size: new Size(820, 600));
            if (!File.Exists(theirs)) view.Intro = $"{other.Name} has no {Path.GetFileName(file)}: the mod uses its defaults there.";
            else
            {
                var (a, b) = (File.ReadAllText(file), File.ReadAllText(theirs));
                view.Intro = TextDiff.Same(a, b) ? $"The same in {here} and {other.Name}." : $"Red lines are only in {here}, green lines only in {other.Name}.";
                foreach (var line in TextDiff.Lines(a, b).Where(l => l.Trim().Length > 0))
                    view.AddRow(null, line[0] == '-' ? Tone.Error : line[0] == '+' ? Tone.Ok : Tone.Muted, line);
            }
            view.AddClose();
            view.ShowDialog(w);
        }, needsRow: true);
        w.AddButton("Copy &to...", () =>
        {
            var files = Picked();
            if (files.Count == 0 || PickSetup("Copy settings to") is not { } other) return;
            var n = ModSettings.Restore(other.Data, files.Select(f => (Path.GetFileName(f), File.ReadAllBytes(f))));
            ShowDropPodGame($"Copied {n} mod settings file{(n == 1 ? "" : "s")} to {other.Name}.");
        }, needsRow: true);
        w.AddButton("&Reset to defaults", () =>
        {
            var files = Picked();
            if (files.Count == 0 || MessageBox.Show(w, $"Reset {files.Count} mod{(files.Count == 1 ? "'s" : "s'")} settings? The file{(files.Count == 1 ? " goes" : "s go")} to the Recycle Bin.", w.Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var f in files)
                try { Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { }
            Fill();
        }, needsRow: true);
        w.AddButton("&Open the Config folder", () => OpenFolder(Path.Combine(data, "Config")));
        w.AddClose();
        w.ShowDialog(this);
    }

    // ------------------------------------------------------------ live log watch

    /// <summary>
    /// While the game runs, reads its log again whenever it grows and puts up a notification for each new error,
    /// naming the mod most likely at fault (clicking it opens the log). When the game closes, says how it went.
    /// </summary>
    void WatchLogWhilePlaying(Process game, string log)
    {
        if (!_s.DropPodWatchLog || _dpScan is not { } scan) return;
        var watch = new LogWatch(log);
        var byId = scan.ById();
        string Name(string key) => byId.TryGetValue(key, out var m) ? m.DisplayName : key;
        var started = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            ModIndex? index = null;
            while (true)
            {
                await Task.Delay(4000);
                bool exited;
                try { exited = game.HasExited; } catch (InvalidOperationException) { exited = true; }
                // The log of an earlier run is still there until the game starts writing its own.
                var fresh = File.Exists(log) && File.GetLastWriteTimeUtc(log) >= started.AddSeconds(-5);
                if (fresh && watch.Changed())
                {
                    try
                    {
                        index ??= new ModIndex(scan.Mods, ModAssemblies.ForMods(scan.Mods));
                        var news = watch.Take(LogAnalysis.Read(log, index));
                        if (news.Count > 0)
                            BeginInvoke(() => Notify.Show(this, $"{_dpGame.Name}: {(news.Count == 1 ? "an error" : $"{news.Count} errors")}", LogWatch.Describe(news, Name), ok: false,
                                () => OpenDropPodLog(log, watch: true)));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                }
                if (exited) break;
            }
            try { BeginInvoke(() => { if (_dpScan != null) ShowDropPodGame(watch.Summary(Name)); }); } catch (InvalidOperationException) { }
        });
    }
}
