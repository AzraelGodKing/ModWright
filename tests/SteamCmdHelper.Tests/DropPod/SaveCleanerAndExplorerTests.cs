using SteamCmdHelper.DropPod.RimWorld;
using Xunit;

namespace SteamCmdHelper.Tests.DropPod;

/// <summary>The save cleaner and the def explorer.</summary>
public sealed class SaveCleanerAndExplorerTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "cleaner_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    string Write(string rel, string text)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    const string Save = """
        <?xml version="1.0" encoding="utf-8"?>
        <savegame>
          <meta>
            <gameVersion>1.6.4630 rev123</gameVersion>
            <modIds><li>ludeon.rimworld</li><li>gone.mod</li><li>kept.mod</li></modIds>
            <modSteamIds><li>0</li><li>111</li><li>222</li></modSteamIds>
            <modNames><li>Core</li><li>Gone Mod</li><li>Kept Mod</li></modNames>
          </meta>
          <game>
            <maps><li>
              <components><li Class="GoneMod.MapComponent_Weather"><x>1</x></li><li Class="RimWorld.MapComponent_Core" /></components>
              <things>
                <thing Class="Building"><def>Gone_Lamp</def><id>Gone_Lamp1</id></thing>
                <thing Class="Building"><def>Frame_Gone_Lamp</def></thing>
                <thing Class="Building"><def>Wall</def></thing>
                <thing Class="Pawn"><def>Human</def><healthTracker><hediffSet><hediffs><li Class="Hediff"><def>Gone_Glow</def></li><li Class="Hediff"><def>Flu</def></li></hediffs></hediffSet></healthTracker></thing>
              </things>
              <storage><thingDefs><li>Gone_Lamp</li><li>Steel</li></thingDefs></storage>
            </li></maps>
          </game>
        </savegame>
        """;

    RemovedMod Gone() => new("gone.mod", "Gone Mod", new HashSet<string> { "Gone_Lamp", "Frame_Gone_Lamp", "Gone_Glow" }, new HashSet<string> { "GoneMod.MapComponent_Weather" });

    [Fact]
    public void A_removed_mods_defs_are_read_with_the_defs_the_game_makes_from_them()
    {
        Write("Gone/Defs/Things.xml", "<Defs><ThingDef><defName>Gone_Lamp</defName></ThingDef><HediffDef><defName>Gone_Glow</defName></HediffDef><ThingDef><defName>Wall</defName></ThingDef></Defs>");
        var m = SaveCleaner.Read("gone.mod", "Gone Mod", Path.Combine(_root, "Gone"), "1.6", new HashSet<string> { "Wall" });
        Assert.Contains("Gone_Lamp", m.DefNames);
        Assert.Contains("Blueprint_Gone_Lamp", m.DefNames);
        Assert.Contains("Gone_Glow", m.DefNames);
        Assert.DoesNotContain("Wall", m.DefNames); // an active mod (or the game) defines it too
        Assert.DoesNotContain("Frame_Gone_Glow", m.DefNames); // only things get frames
    }

    [Fact]
    public void Planning_counts_what_would_go_and_changes_nothing()
    {
        var path = Write("Saves/Colony.rws", Save);
        var plan = SaveCleaner.Plan(path, new[] { Gone() });
        Assert.Contains(plan, p => p.What == "Class GoneMod.MapComponent_Weather" && p.Count == 1);
        Assert.Contains(plan, p => p.What == "Thing of Gone_Lamp");
        Assert.Contains(plan, p => p.What == "Thing of Frame_Gone_Lamp");
        Assert.Contains(plan, p => p.What == "Hediff of Gone_Glow");
        Assert.Contains(plan, p => p.What == "List entry Gone_Lamp");
        Assert.Equal(5, plan.Sum(p => p.Count));
        Assert.Equal(Save, File.ReadAllText(path));
    }

    [Fact]
    public void Cleaning_removes_the_leftovers_and_the_mod_from_the_list_after_a_backup()
    {
        var path = Write("Saves/Colony.rws", Save);
        var (removed, backup) = SaveCleaner.Clean(path, new[] { Gone() }, Path.Combine(_root, "Backups"), new DateTime(2026, 12, 11, 20, 0, 0));
        Assert.Equal(5, removed.Sum(r => r.Count));
        Assert.Equal(Save, File.ReadAllText(backup));
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("Gone_", text);
        Assert.DoesNotContain("GoneMod", text);
        Assert.Contains("<def>Wall</def>", text);
        Assert.Contains("<def>Flu</def>", text);
        Assert.Contains("<li>Steel</li>", text);
        // The header lists stay in step: Gone Mod is out of all three.
        var (_, mods) = RimWorldSaves.ReadMeta(File.OpenRead(path), "Colony");
        Assert.Equal(new[] { "ludeon.rimworld", "kept.mod" }, mods.Mods.Select(m => m.Id));
        Assert.Equal("222", mods.Mods[1].WorkshopId);
        Assert.Equal("Kept Mod", mods.Mods[1].Name);
    }

    [Fact]
    public void The_explorer_shows_who_defines_and_patches_a_def()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Core"));
        Write("Core/Defs/Things.xml", "<Defs><ThingDef><defName>Gun_Rifle</defName><label>rifle</label></ThingDef><ThingDef><defName>Gun_Pistol</defName></ThingDef></Defs>");
        Write("A/Patches/P.xml", "<Patch><Operation Class=\"PatchOperationReplace\"><xpath>Defs/ThingDef[defName=\"Gun_Rifle\"]/label</xpath><value><label>big rifle</label></value></Operation>"
                                + "<Operation Class=\"PatchOperationRemove\"><xpath>Defs/ThingDef[defName=\"Gun_Pistol\"]</xpath></Operation></Patch>");
        Write("B/Defs/More.xml", "<Defs><ThingDef><defName>Gun_Rifle</defName><label>other rifle</label></ThingDef></Defs>");
        var mods = new[]
        {
            new XmlMod("core", "Core", "ludeon.rimworld", Path.Combine(_root, "Core"), true),
            new XmlMod("a", "A", "a", Path.Combine(_root, "A"), false),
            new XmlMod("b", "B", "b", Path.Combine(_root, "B"), false),
        };
        var defs = XmlPatchSim.Explore(mods, "1.6");
        var rifle = defs.Single(d => d.Name == "Gun_Rifle");
        Assert.Equal(new[] { "core", "b" }, rifle.DefinedBy.Select(x => x.Mod));
        var step = Assert.Single(rifle.Patches);
        Assert.Equal(("a", "PatchOperationReplace"), (step.Mod, step.Operation));
        Assert.Contains("big rifle", rifle.Final); // B's copy loads after Core's, A's patch runs on both, and the last one wins
        var pistol = defs.Single(d => d.Name == "Gun_Pistol");
        Assert.Null(pistol.Final);
        Assert.Equal("PatchOperationRemove", Assert.Single(pistol.Patches).Operation);
    }
}
