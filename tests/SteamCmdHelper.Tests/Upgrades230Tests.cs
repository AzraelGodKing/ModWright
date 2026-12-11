using SteamCmdHelper.DropPod;
using SteamCmdHelper.DropPod.RimWorld;
using Xunit;

namespace SteamCmdHelper.Tests;

/// <summary>The translation kit, the comment inbox, the Drop Pod's search filter, the live log watch and the settings diff.</summary>
public sealed class Upgrades230Tests : IDisposable
{
    readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    string P(string rel) => Path.Combine(_repo.Root, ProjectConfig.Norm(rel));

    // ------------------------------------------------------------ translation kit

    string TranslatedMod()
    {
        _repo.Write("T/Languages/English/Keyed/Main.xml", "<LanguageData><T_Hello>Hello</T_Hello><T_Bye>Bye</T_Bye></LanguageData>");
        _repo.Write("T/Defs/Things.xml", "<Defs><ThingDef><defName>Lamp</defName><label>lamp</label><description>Gives light.</description><size>(1,1)</size></ThingDef>"
                                         + "<ThingDef Abstract=\"True\" Name=\"Base\"><label>base</label></ThingDef></Defs>");
        _repo.Write("T/Languages/German (Deutsch)/Keyed/Main.xml", "<LanguageData><T_Hello>Hallo</T_Hello></LanguageData>");
        _repo.Write("T/Languages/German (Deutsch)/DefInjected/ThingDef/Things.xml", "<LanguageData><Lamp.label>Lampe</Lamp.label></LanguageData>");
        return P("T");
    }

    [Fact]
    public void The_kit_reads_english_from_keyed_and_defs()
    {
        var en = TranslationKit.English(TranslatedMod());
        Assert.Equal(new[] { "T_Bye", "T_Hello", "ThingDef/Lamp.description", "ThingDef/Lamp.label" }, en.Select(k => k.Id).Order(StringComparer.Ordinal));
        Assert.Equal("Gives light.", en.Single(k => k.Key == "Lamp.description").English);
    }

    [Fact]
    public void Coverage_and_stubs_fill_the_gaps_in_english()
    {
        var mod = TranslatedMod();
        var en = TranslationKit.English(mod);
        var de = Assert.Single(TranslationKit.Coverage(mod, en));
        Assert.Equal((2, 4, 0), (de.Translated, de.Total, de.Stubbed));
        Assert.Equal(new[] { "T_Bye", "ThingDef/Lamp.description" }, de.Missing.Select(k => k.Id).Order(StringComparer.Ordinal));

        Assert.Equal(2, TranslationKit.WriteStubs(mod, "German (Deutsch)", en));
        Assert.Contains("<T_Bye>Bye</T_Bye>", File.ReadAllText(P("T/Languages/German (Deutsch)/Keyed/_Untranslated.xml")));
        Assert.Contains("Gives light.", File.ReadAllText(P("T/Languages/German (Deutsch)/DefInjected/ThingDef/_Untranslated.xml")));
        var after = TranslationKit.CoverageOf(mod, "German (Deutsch)", en);
        Assert.Equal((2, 2), (after.Missing.Count, after.Stubbed)); // stubs are still English, so still to do
    }

    [Fact]
    public void A_sheet_goes_out_and_comes_back()
    {
        var mod = TranslatedMod();
        var en = TranslationKit.English(mod);
        var csv = TranslationKit.ExportCsv(mod, "German (Deutsch)", en);
        var rows = TranslationKit.ParseCsv(csv);
        Assert.Equal(new[] { "Language", "Kind", "DefType", "Key", "English", "Translation" }, rows[0]);
        Assert.Contains(rows, r => r[3] == "T_Hello" && r[5] == "Hallo");

        var filled = csv.Replace("T_Bye,Bye,", "T_Bye,Bye,\"Tschüss, \"\"bis bald\"\"\"").Replace("Lamp.label,lamp,Lampe", "Lamp.label,lamp,Leuchte");
        var done = TranslationKit.ImportCsv(mod, filled);
        Assert.Equal(3, done["German (Deutsch)"]); // T_Hello (unchanged), T_Bye and Lamp.label
        Assert.Contains("Leuchte", File.ReadAllText(P("T/Languages/German (Deutsch)/DefInjected/ThingDef/Things.xml")));
        Assert.Contains("Tschüss, \"bis bald\"", File.ReadAllText(P("T/Languages/German (Deutsch)/Keyed/Imported.xml")));
        Assert.Single(TranslationKit.CoverageOf(mod, "German (Deutsch)", en).Missing); // only the description is left
    }

    [Fact]
    public void Csv_keeps_quotes_commas_and_line_breaks()
    {
        var rows = TranslationKit.ParseCsv("﻿a,\"b,c\",\"d\"\"e\"\r\n\"multi\nline\",x\n");
        Assert.Equal(new[] { "a", "b,c", "d\"e" }, rows[0]);
        Assert.Equal(new[] { "multi\nline", "x" }, rows[1]);
    }

    // ------------------------------------------------------------ comment inbox

    const string CommentsHtml = """
        <div data-panel="{}" class="commentthread_comment responsive_body_text   " id="comment_111" style="">
          <div class="commentthread_comment_content">
            <a class="hoverunderline commentthread_author_link" href="https://steamcommunity.com/id/x"  data-miniprofile="42">
              <bdi>Player &amp; Co</bdi></a>
            <div class="commentthread_comment_timestamp" title="t" data-timestamp="1795401707">Nov 22</div>
            <div class="commentthread_comment_text" id="comment_content_111">
              Got red errors on load<br>with Strata, log: https://gist.example	</div>
            <div class="comment_footer_ctn"></div>
          </div>
        </div>
        <div data-panel="{}" class="commentthread_comment responsive_body_text   " id="comment_222" style="">
          <div class="commentthread_comment_content">
            <a class="hoverunderline commentthread_author_link" href="https://steamcommunity.com/id/me"  data-miniprofile="7">
              <bdi>Owner</bdi></a>
            <div class="commentthread_comment_timestamp" data-timestamp="1795401800">Nov 22</div>
            <div class="commentthread_comment_text" id="comment_content_222">Love it, thanks!</div>
            <div class="comment_footer_ctn"></div>
          </div>
        </div>
        """;

    [Fact]
    public void Comments_are_read_from_steams_html_and_bug_reports_flagged()
    {
        var list = WorkshopComments.Parse("999", CommentsHtml);
        Assert.Equal(2, list.Count);
        var a = list[0];
        Assert.Equal(("111", "Player & Co", 42L), (a.Id, a.Author, a.AuthorId));
        Assert.Equal("Got red errors on load\nwith Strata, log: https://gist.example", a.Text);
        Assert.True(a.Flagged);
        Assert.False(list[1].Flagged);
        Assert.Equal("76561198010988240", WorkshopComments.OwnerIn("x commentthread_PublishedFile_Public_76561198010988240_999 y", "999"));
        Assert.Null(WorkshopComments.OwnerIn("nothing", "999"));
    }

    [Fact]
    public void Handled_marks_are_kept()
    {
        var file = P("inbox.json");
        WorkshopComments.SetHandled(new[] { "1", "2" }, true, file);
        WorkshopComments.SetHandled(new[] { "1" }, false, file);
        Assert.Equal(new[] { "2" }, WorkshopComments.Handled(file));
    }

    // ------------------------------------------------------------ the Drop Pod's filter

    static ModFilterRow Row(string name, ModSource source, bool active, bool problem = false, string tag = "", string note = "", params string[] versions)
    {
        var m = new ModManifest { Name = name, Id = "a." + name.ToLowerInvariant(), Source = source, Folder = "/mods/" + name };
        m.Authors.Add("Oskar Potocki");
        m.SupportedVersions.AddRange(versions);
        return new ModFilterRow(m, new[] { name, "Oskar Potocki", m.Id }, active, problem, tag, note);
    }

    [Fact]
    public void Filter_words_and_keys_narrow_the_list()
    {
        var strata = Row("Strata", ModSource.Local, true, tag: "Red", note: "my mod", versions: new[] { "1.6", "1.7" });
        var core = Row("Core", ModSource.Official, true, versions: "1.6");
        var lost = Row("Lost", ModSource.Workshop, false, problem: true, versions: "1.5");
        bool M(string q, ModFilterRow r) => new ModFilter(q).Matches(r);

        Assert.True(new ModFilter("  ").IsEmpty);
        Assert.True(M("strat", strata));
        Assert.False(M("strat core", strata)); // every word has to match
        Assert.True(M("tag:red", strata) && !M("tag:red", core));
        Assert.True(M("source:game", core) && !M("source:game", strata) && M("source:workshop", lost) && M("source:local", strata));
        Assert.True(M("version:1.7", strata) && !M("version:1.7", core));
        Assert.True(M("active:no", lost) && !M("active:no", strata) && M("active:yes", strata));
        Assert.True(M("problem:yes", lost) && !M("problem:yes", strata));
        Assert.True(M("note:", strata) && !M("note:", core));
        Assert.True(M("-source:game", strata) && !M("-source:game", core));
        Assert.True(M("author:\"Oskar Potocki\"", core));
    }

    // ------------------------------------------------------------ live log watch

    static LogReport Report(int lines, params string[] errors) =>
        new(null, errors.Select(e => new LogIssue(LogLevel.Error, e, e, 1, new[] { new ModBlame("strata", Blame.Code) }, 1)).ToList(),
            new Dictionary<string, int> { ["strata"] = errors.Length }, lines, false);

    [Fact]
    public void The_log_watch_tells_about_each_new_error_once()
    {
        var w = new LogWatch("Player.log");
        Assert.Equal(new[] { "A" }, w.Take(Report(10, "A")).Select(i => i.Title));
        Assert.Equal(new[] { "B" }, w.Take(Report(20, "A", "B")).Select(i => i.Title));
        Assert.Empty(w.Take(Report(30, "A", "B")));
        Assert.Equal(new[] { "A" }, w.Take(Report(5, "A")).Select(i => i.Title)); // a new run of the game starts over
        Assert.Contains("most likely from Strata", LogWatch.Describe(new[] { Report(1, "X").Issues[0] }, _ => "Strata"));
        Assert.Contains("1 error in its log, most from Strata (1)", w.Summary(_ => "Strata"));
    }

    // ------------------------------------------------------------ settings diff

    [Fact]
    public void A_diff_marks_lines_only_in_one_copy()
    {
        var d = TextDiff.Lines("<a>\n<b>1</b>\n</a>", "<a>\r\n<b>2</b>\r\n</a>\r\n");
        Assert.Equal(new[] { "  <a>", "- <b>1</b>", "+ <b>2</b>", "  </a>" }, d);
        Assert.True(TextDiff.Same("x  \r\ny", "x\ny\n"));
    }
}
