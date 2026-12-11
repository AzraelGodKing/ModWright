using SteamCmdHelper.DropPod.RimWorld;

namespace SteamCmdHelper;

/// <summary>
/// The Drop Pod's def explorer: every def the game, the DLC and the active mods define, searchable by name or type,
/// with who defines it (the last one in load order wins), which patches change it in what order, and its XML once
/// every patch has run.
/// </summary>
public sealed class DefExplorerForm : Form
{
    readonly TextBox _search = new() { Dock = DockStyle.Fill, AccessibleName = "Search defs", PlaceholderText = "defName, def type or mod (type:ThingDef patched:yes mod:Strata)" };
    readonly ListView _list = new() { View = View.Details, FullRowSelect = true, HideSelection = false, Dock = DockStyle.Fill, MultiSelect = false, AccessibleName = "Defs", VirtualMode = true };
    readonly TextBox _details = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, AccessibleName = "The def's history and final XML" };
    readonly Label _count = new() { AutoSize = true, UseMnemonic = false };
    readonly Func<CancellationToken, List<DefEntry>> _load;
    readonly Func<string, string> _name;
    List<DefEntry> _all = new();
    List<DefEntry> _shown = new();
    readonly Debouncer _pause;

    public DefExplorerForm(Func<CancellationToken, List<DefEntry>> load, Func<string, string> name)
    {
        _load = load;
        _name = name;
        Text = "Def explorer";
        Font = Theme.BodyFont;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Size = new Size((int)(1100 * Theme.TextScale), (int)(700 * Theme.TextScale));
        MinimumSize = new Size(640, 400);
        _details.Font = new Font(FontFamily.GenericMonospace, Theme.BodyFont.Size);
        foreach (var (col, width) in new[] { ("Type", 150), ("defName", 260), ("Defined by", 220), ("Patches", 70) })
            _list.Columns.Add(Localizer.T(col), (int)(width * Theme.TextScale));
        _list.RetrieveVirtualItem += (_, e) =>
        {
            var d = _shown[e.ItemIndex];
            e.Item = new ListViewItem(new[] { d.Type, d.Name, _name(d.DefinedBy[^1].Mod) + (d.DefinedBy.Count > 1 ? $" (+{d.DefinedBy.Count - 1})" : ""), d.Patches.Count == 0 ? "" : d.Patches.Count.ToString() })
            {
                ForeColor = Theme.Of(d.Final == null ? Tone.Error : d.DefinedBy.Count > 1 ? Tone.Warn : d.Patches.Count > 0 ? Tone.Normal : Tone.Muted),
            };
        };
        _list.SelectedIndexChanged += (_, _) => ShowSelected();
        _pause = new Debouncer(200, Filter);
        _search.TextChanged += (_, _) => _pause.Poke();
        Disposed += (_, _) => _pause.Dispose();

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(_details);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(_search, 0, 0);
        root.Controls.Add(_count, 0, 1);
        root.Controls.Add(split, 0, 2);
        Controls.Add(root);
        Shown += async (_, _) =>
        {
            try { split.SplitterDistance = split.Width * 9 / 20; } catch (InvalidOperationException) { }
            _count.Text = "Reading every active mod's Defs and running their patches...";
            try { _all = await Task.Run(() => _load(CancellationToken.None)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _count.Text = "Could not read the defs: " + e.Message; return; }
            Filter();
            _search.Focus();
        };
        var close = new Button { DialogResult = DialogResult.Cancel, Size = new Size(0, 0), TabStop = false };
        Controls.Add(close);
        CancelButton = close;
        Theme.Apply(this);
    }

    /// <summary>Plain words match the type, defName or a mod's name; type:, mod: and patched:yes/no narrow it.</summary>
    void Filter()
    {
        var words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Match(DefEntry d)
        {
            foreach (var w in words)
            {
                var (key, value) = w.IndexOf(':') is var i and > 0 ? (w[..i].ToLowerInvariant(), w[(i + 1)..]) : ("", w);
                var ok = key switch
                {
                    "type" => d.Type.Contains(value, StringComparison.OrdinalIgnoreCase),
                    "mod" => d.DefinedBy.Any(x => _name(x.Mod).Contains(value, StringComparison.OrdinalIgnoreCase)) || d.Patches.Any(p => _name(p.Mod).Contains(value, StringComparison.OrdinalIgnoreCase)),
                    "patched" => value.StartsWith('y') == d.Patches.Count > 0,
                    _ => d.Name.Contains(value, StringComparison.OrdinalIgnoreCase) || d.Type.Contains(value, StringComparison.OrdinalIgnoreCase),
                };
                if (!ok) return false;
            }
            return true;
        }
        _shown = _all.Where(Match).ToList();
        _list.VirtualListSize = _shown.Count;
        _list.SelectedIndices.Clear();
        _list.Invalidate();
        _count.Text = $"{_shown.Count:N0} of {_all.Count:N0} defs. Orange: more than one mod defines it (the last one wins). Red: a patch removed it.";
        if (_shown.Count > 0) _list.SelectedIndices.Add(0);
        else _details.Text = "";
    }

    void ShowSelected()
    {
        if (_list.SelectedIndices.Count == 0 || _list.SelectedIndices[0] >= _shown.Count) return;
        var d = _shown[_list.SelectedIndices[0]];
        var lines = new List<string> { $"{d.Type} {d.Name}" + (d.Parent != null ? $"  (inherits from {d.Parent})" : ""), "", "Defined by, in load order:" };
        lines.AddRange(d.DefinedBy.Select((x, i) => $"  {i + 1}. {_name(x.Mod)}  {Path.GetFileName(x.File)}" + (i == d.DefinedBy.Count - 1 && d.DefinedBy.Count > 1 ? "  (wins)" : "")));
        lines.Add("");
        if (d.Patches.Count == 0) lines.Add("No patch changes it.");
        else
        {
            lines.Add("Patched by, in the order they run:");
            lines.AddRange(d.Patches.Select((p, i) => $"  {i + 1}. {_name(p.Mod)}: {p.Operation} in {Path.GetFileName(p.File)}\n       {p.XPath}"));
        }
        lines.Add("");
        lines.Add(d.Final == null ? "A patch removed it: the game ends up without it." : "Final XML, after every patch (before ParentName inheritance):");
        if (d.Final != null) lines.Add(d.Final);
        _details.Text = string.Join(Environment.NewLine, lines.SelectMany(l => l.Split('\n')));
    }
}
