using Xunit;

namespace SteamCmdHelper.Tests;

/// <summary>The checks that read a mod's DLLs: against a new game build, for Multiplayer, and against the last upload for saves.</summary>
public sealed class CodeChecksTests : IDisposable
{
    readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    string P(string rel) => Path.Combine(_repo.Root, ProjectConfig.Norm(rel));

    /// <summary>A stand-in for Harmony's attributes, in a "0Harmony" assembly like the real one.</summary>
    string Harmony() => File.Exists(P("lib/0Harmony.dll")) ? P("lib/0Harmony.dll") : Compiler.Dll(P("lib/0Harmony.dll"), "0Harmony", """
        namespace HarmonyLib {
          public enum MethodType { Normal, Getter, Setter, Constructor, StaticConstructor }
          [System.AttributeUsage(System.AttributeTargets.All, AllowMultiple = true)]
          public class HarmonyPatch : System.Attribute {
            public HarmonyPatch(System.Type t, string m) {}
            public HarmonyPatch(System.Type t, string m, MethodType k) {}
          }
          public class HarmonyPrefix : System.Attribute {}
          public class HarmonyPostfix : System.Attribute {}
        }
        """);

    /// <summary>The game's code, before and after an update.</summary>
    string Game(string dir, bool updated) => Compiler.Dll(P(dir + "/Assembly-CSharp.dll"), "Assembly-CSharp", updated ? """
        namespace Verse {
          public class Thing { public int stackCount; public virtual void Tick() {} }
          public class Pawn : Thing {
            public void Kill(object dinfo, object exactCulprit, bool extra) {}
            public string LabelCap => "";
          }
          public interface IExposable { void ExposeData(); }
          public static class Scribe_Values { public static void Look<T>(ref T value, string label, T defaultValue = default) {} }
        }
        namespace RimWorld {
          public static class TradeUtility { public static void LaunchThingsOfType(object resDef, int debt, object map, object trader) {} }
        }
        """ : """
        namespace Verse {
          public class Thing { public int stackCount; public int hitPoints; public virtual void Tick() {} }
          public class Pawn : Thing {
            public void Kill(object dinfo, object exactCulprit) {}
            public void Notify_Moved() {}
            public string LabelCap => "";
          }
          public interface IExposable { void ExposeData(); }
          public static class Scribe_Values { public static void Look<T>(ref T value, string label, T defaultValue = default) {} }
        }
        namespace RimWorld {
          public static class TradeUtility { public static void LaunchThingsOfType(object resDef, int debt, object map, object trader) {} }
        }
        """);

    const string ModCode = """
        using HarmonyLib;
        namespace MyMod {
          [HarmonyPatch(typeof(RimWorld.TradeUtility), "LaunchThingsOfType")]
          public static class Patch_Launch { public static void Prefix(int debt, object map) {} }
          [HarmonyPatch(typeof(Verse.Pawn), "Notify_Moved")]
          public static class Patch_Moved { public static void Postfix(Verse.Pawn __instance) {} }
          [HarmonyPatch(typeof(Verse.Pawn), "LabelCap", MethodType.Getter)]
          public static class Patch_Label { public static void Postfix(ref string __result) {} }
          public static class Uses {
            public static void Go(Verse.Pawn p) { p.Kill(null, null); p.hitPoints = 3; p.Tick(); }
          }
        }
        """;

    [Fact]
    public void A_mod_built_against_the_game_fits_it()
    {
        var game = Game("old", updated: false);
        var dll = Compiler.Dll(P("Mod/1.6/Assemblies/MyMod.dll"), "MyMod", ModCode, game, Harmony());
        var scan = DllScan.Read(game)!;
        Assert.Empty(GameUpdateImpact.Check(dll, scan));
    }

    [Fact]
    public void A_game_update_shows_the_patches_and_calls_it_breaks()
    {
        var oldGame = Game("old", updated: false);
        var newGame = Game("new", updated: true);
        var dll = Compiler.Dll(P("Mod/1.6/Assemblies/MyMod.dll"), "MyMod", ModCode, oldGame, Harmony());
        var found = GameUpdateImpact.Check(dll, DllScan.Read(newGame)!);

        // Harmony fills arguments by name: TradeUtility's "debt" still exists, "map" too, so that patch is fine.
        Assert.DoesNotContain(found, f => f.Target.Contains("LaunchThingsOfType"));
        Assert.Contains(found, f => f.What == "Harmony patch" && f.Target == "Verse.Pawn.Notify_Moved" && f.Problem.Contains("method is gone"));
        Assert.DoesNotContain(found, f => f.Target.Contains("LabelCap"));
        Assert.Contains(found, f => f.What == "Uses" && f.Target == "Verse.Pawn.Kill" && f.Problem.Contains("no longer takes 2 arguments (now 3)"));
        Assert.Contains(found, f => f.What == "Uses" && f.Target == "Verse.Thing.hitPoints" && f.Problem.Contains("field is gone"));
        Assert.DoesNotContain(found, f => f.Target.Contains("Tick"));
    }

    [Fact]
    public void A_renamed_parameter_breaks_a_patch_that_names_it()
    {
        var game = Compiler.Dll(P("g2/Assembly-CSharp.dll"), "Assembly-CSharp", "namespace RimWorld { public static class TradeUtility { public static void LaunchThingsOfType(object resDef, int debt, object map, object trader) {} } }");
        var renamed = Compiler.Dll(P("g3/Assembly-CSharp.dll"), "Assembly-CSharp", "namespace RimWorld { public static class TradeUtility { public static void LaunchThingsOfType(object resDef, int amount, object map, object trader) {} } }");
        var dll = Compiler.Dll(P("Mod2/Assemblies/Mod2.dll"), "Mod2",
            "using HarmonyLib; [HarmonyPatch(typeof(RimWorld.TradeUtility), \"LaunchThingsOfType\")] public static class P { public static void Prefix(int debt) {} }", game, Harmony());
        Assert.Empty(GameUpdateImpact.Check(dll, DllScan.Read(game)!));
        var f = Assert.Single(GameUpdateImpact.Check(dll, DllScan.Read(renamed)!));
        Assert.Contains("no parameter named debt", f.Problem);
        Assert.Contains("amount", f.Problem);
    }

    [Fact]
    public void The_game_dll_is_found_under_the_data_folder()
    {
        var dll = _repo.Write("Game/RimWorldWin64_Data/Managed/Assembly-CSharp.dll", "x");
        Assert.Equal(dll, GameUpdateImpact.GameDll(P("Game")));
        Assert.Null(GameUpdateImpact.GameDll(P("Nothing")));
    }

    [Fact]
    public void The_multiplayer_check_points_at_randomness_and_clocks()
    {
        var mod = P("MpMod");
        _repo.Write("MpMod/About/About.xml", "<ModMetaData><packageId>a.b</packageId></ModMetaData>");
        Compiler.Dll(P("MpMod/Assemblies/MpMod.dll"), "MpMod", """
            namespace MpMod {
              public class Comp {
                public int Roll() => new System.Random().Next(10);
                public bool Late() => System.DateTime.Now.Hour > 20;
                public int Fine(int a) => a + 1;
              }
            }
            """);
        var r = MultiplayerCheck.Check(mod);
        Assert.Contains(r.Findings, f => f.Risk == "System.Random" && f.Where.Contains("MpMod.Comp.Roll"));
        Assert.Contains(r.Findings, f => f.Risk.StartsWith("The clock") && f.Where.Contains("MpMod.Comp.Late"));
        Assert.DoesNotContain(r.Findings, f => f.Where.Contains("MpMod.Comp.Fine"));
        Assert.False(r.UsesApi);
        Assert.Contains(MultiplayerCheck.Describe(r), l => l.Contains("Doesn't use the Multiplayer API"));
    }

    [Fact]
    public void Save_breaks_list_removed_defs_saved_classes_and_labels()
    {
        var game = Game("old", updated: false);
        const string v1 = """
            namespace MyMod {
              public class CompGlow : Verse.IExposable {
                int level; string mode;
                public void ExposeData() { Verse.Scribe_Values.Look(ref level, "level", 0); Verse.Scribe_Values.Look(ref mode, "mode", "bright"); }
              }
              public class MapComponent_Old : Verse.IExposable { public void ExposeData() {} }
              public class Helper {}
            }
            """;
        const string v2 = """
            namespace MyMod {
              public class CompGlow : Verse.IExposable {
                int level; string mode;
                public void ExposeData() { Verse.Scribe_Values.Look(ref level, "glowLevel", 0); Verse.Scribe_Values.Look(ref mode, "mode", "bright"); }
              }
            }
            """;
        _repo.Write("Old/Defs/Things.xml", "<Defs><ThingDef><defName>Lamp</defName></ThingDef><ThingDef><defName>OldLamp</defName></ThingDef><ThingDef Abstract=\"True\" Name=\"Base\"/></Defs>");
        _repo.Write("New/Defs/Things.xml", "<Defs><ThingDef><defName>Lamp</defName></ThingDef></Defs>");
        Compiler.Dll(P("Old/Assemblies/MyMod.dll"), "MyMod", v1, game);
        Compiler.Dll(P("New/Assemblies/MyMod.dll"), "MyMod", v2, game);

        var breaks = SaveBreakCheck.Compare(P("Old"), P("New"));
        Assert.Contains(breaks, b => b.Kind == "Def" && b.Name == "ThingDef/OldLamp");
        Assert.Contains(breaks, b => b.Kind == "Class" && b.Name == "MyMod.MapComponent_Old");
        Assert.DoesNotContain(breaks, b => b.Name == "MyMod.Helper"); // never saved
        var label = Assert.Single(breaks, b => b.Kind == "Saved value");
        Assert.Equal("MyMod.CompGlow \"level\"", label.Name);
        Assert.Contains("\"glowLevel\"", label.Problem);
        Assert.Empty(SaveBreakCheck.Compare(P("New"), P("New")));
    }
}
