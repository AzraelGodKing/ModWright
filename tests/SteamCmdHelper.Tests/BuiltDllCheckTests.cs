using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace SteamCmdHelper.Tests;

/// <summary>The pre-upload check that a mod's shipped DLLs come from the same build as its Defs and code.</summary>
public sealed class BuiltDllCheckTests : IDisposable
{
    readonly TempRepo _repo = new();
    readonly ProjectConfig _cfg = TestConfig.RimWorld();

    public void Dispose() => _repo.Dispose();

    /// <summary>Writes a real (empty) .NET assembly that defines these types, so the check reads true metadata.</summary>
    string Dll(string rel, params string[] types)
    {
        var md = new MetadataBuilder();
        var name = Path.GetFileNameWithoutExtension(rel);
        md.AddModule(0, md.GetOrAddString(name + ".dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        md.AddAssembly(md.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, 0, AssemblyHashAlgorithm.Sha1);
        md.AddTypeDefinition(default, default, md.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        foreach (var t in types)
        {
            var dot = t.LastIndexOf('.');
            md.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Class, md.GetOrAddString(t[..dot]), md.GetOrAddString(t[(dot + 1)..]),
                default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        }
        var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md), new BlobBuilder());
        var blob = new BlobBuilder();
        pe.Serialize(blob);
        var path = Path.Combine(_repo.Root, ProjectConfig.Norm(rel));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var f = File.Create(path)) blob.WriteContentTo(f);
        return path;
    }

    string Mod()
    {
        var dir = _repo.AddMod("Alpha", built: false, supportedVersions: new[] { "1.6", "1.7" });
        _repo.Write("Alpha/Defs/Buttons.xml", "<Defs><MainButtonDef><defName>A</defName><tabWindowClass>Alpha.MainTabWindow_Alpha</tabWindowClass></MainButtonDef>"
            + "<ThingDef><defName>B</defName><thingClass>Building</thingClass><comps><li Class=\"Alpha.CompProperties_Glow\"/><li Class=\"OtherMod.CompProperties_X\"/></comps></ThingDef></Defs>");
        return dir;
    }

    [Fact]
    public void Dlls_that_have_every_type_the_defs_name_pass()
    {
        var dir = Mod();
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        Assert.Empty(BuiltDllCheck.Check(dir, dir));
    }

    [Fact]
    public void A_type_the_defs_name_but_an_old_dll_lacks_blocks_for_that_version_only()
    {
        // Deep Colony 2.0.0: new Defs named a main tab the 1.10.0 DLL never had. Other mods' types (OtherMod.*) are not ours to check.
        var dir = Mod();
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");

        var f = Assert.Single(BuiltDllCheck.Check(dir, dir));

        Assert.Equal(DllCheckLevel.Block, f.Level);
        Assert.StartsWith("RimWorld 1.6: the Defs name Alpha.MainTabWindow_Alpha, which 1.6/Assemblies/Alpha.dll does not have", f.Message);
    }

    [Fact]
    public void Load_folders_decide_which_defs_go_with_which_dll()
    {
        var dir = _repo.AddMod("Alpha", built: false, supportedVersions: new[] { "1.6", "1.7" });
        _repo.Write("Alpha/LoadFolders.xml", "<loadFolders><v1.6><li>/</li><li>1.6</li></v1.6><v1.7><li>/</li><li>1.7</li><li>Extra</li></v1.7></loadFolders>");
        _repo.Write("Alpha/Extra/Defs/New.xml", "<Defs><ThingDef><defName>N</defName><placeWorkers><li>Alpha.PlaceWorker_New</li></placeWorkers></ThingDef></Defs>");
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.Old");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.Old");

        var f = Assert.Single(BuiltDllCheck.Check(dir, dir));

        Assert.StartsWith("RimWorld 1.7: the Defs name Alpha.PlaceWorker_New", f.Message);
    }

    [Fact]
    public void A_dll_older_than_the_source_blocks()
    {
        // Strata 3.12.0: the code had moved on, but the DLLs were from a build days before.
        var dir = _repo.AddMod("Alpha", built: false);
        var src = _repo.Write("Alpha/Source/Alpha.csproj", "<Project><PropertyGroup><AssemblyName>Alpha</AssemblyName></PropertyGroup></Project>");
        var code = _repo.Write("Alpha/Source/Comp.cs", "class C {}");
        var junk = _repo.Write("Alpha/Source/obj/Generated.cs", "class G {}");
        var dll = Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.Comp");
        var other = Dll("Alpha/1.6/Assemblies/SomeLibrary.dll", "SomeLibrary.Thing"); // not built here, so its age says nothing
        var built = DateTime.UtcNow.AddDays(-3);
        foreach (var f in new[] { src, dll, other }) File.SetLastWriteTimeUtc(f, built);
        File.SetLastWriteTimeUtc(code, built.AddDays(-1));
        File.SetLastWriteTimeUtc(junk, DateTime.UtcNow);
        Assert.Empty(BuiltDllCheck.Check(dir, dir));

        File.SetLastWriteTimeUtc(code, DateTime.UtcNow);
        var stale = Assert.Single(BuiltDllCheck.Check(dir, dir));
        Assert.Equal(DllCheckLevel.Block, stale.Level);
        Assert.StartsWith("1.6/Assemblies/Alpha.dll was built ", stale.Message);
        Assert.Contains("before the last change to Source/Comp.cs", stale.Message);

        Assert.Empty(BuiltDllCheck.Check(dir, sourceMod: null)); // an upload from another commit skips the time check
    }

    [Fact]
    public void The_same_dll_in_two_version_folders_is_a_warning_when_each_has_its_own_project()
    {
        var dir = Mod();
        _repo.Write("Alpha/Source/Alpha.csproj", "<Project><PropertyGroup><AssemblyName>Alpha</AssemblyName></PropertyGroup></Project>");
        var a = Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        Directory.CreateDirectory(Path.Combine(dir, "1.7", "Assemblies"));
        File.Copy(a, Path.Combine(dir, "1.7", "Assemblies", "Alpha.dll"));

        Assert.Empty(BuiltDllCheck.Check(dir, dir)); // one project: copying its DLL to each version is on purpose
        _repo.Write("Alpha/Source/Alpha.1.7.csproj", "<Project><PropertyGroup><AssemblyName>Alpha</AssemblyName></PropertyGroup></Project>");
        foreach (var p in Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories).Where(p => !p.Contains("Source"))) File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(1));

        var f = Assert.Single(BuiltDllCheck.Check(dir, dir));

        Assert.Equal(DllCheckLevel.Warn, f.Level);
        Assert.StartsWith("1.6/Assemblies/Alpha.dll and 1.7/Assemblies/Alpha.dll are the same file", f.Message);
    }

    [Fact]
    public async Task The_upload_stops_unless_the_user_says_upload_anyway()
    {
        Mod();
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        var mod = ModScanner.Scan(_repo.Root, _cfg).Single();
        Assert.True(mod.Ready); // the scan only warns: a build step may still fix it before packaging
        Assert.Contains(mod.Warnings, w => w.Contains("Alpha.MainTabWindow_Alpha") && w.Contains("upload anyway"));

        var asked = new List<string>();
        var pub = new Publisher(_repo.Root, _cfg, "steamcmd", "modder", Path.Combine(_repo.Root, "_tmp"))
        {
            UploadStaleDlls = (_, why, canRebuild) => { asked.AddRange(why); Assert.False(canRebuild); return StaleDllChoice.Stop; }, // no Source to build
        };
        var stopped = await pub.RunAsync(mod, false, CancellationToken.None);
        Assert.False(stopped.Ok);
        Assert.StartsWith("The DLLs look out of date: RimWorld 1.6: the Defs name Alpha.MainTabWindow_Alpha", stopped.Message);
        Assert.Single(asked);

        var anyway = new Publisher(_repo.Root, _cfg, "steamcmd", "modder", Path.Combine(_repo.Root, "_tmp")) { UploadStaleDlls = (_, _, _) => StaleDllChoice.UploadAnyway };
        var log = new List<string>();
        anyway.Log += log.Add;
        Assert.True((await anyway.RunAsync(mod, false, CancellationToken.None)).Ok);
        Assert.Contains(log, l => l.StartsWith("Warning (uploading anyway): RimWorld 1.6"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebuild_and_upload_builds_the_mod_then_packages_it_again(bool withoutAsking)
    {
        Mod();
        _repo.Write("Alpha/Source/Alpha.csproj", "<Project/>");
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        var mod = ModScanner.Scan(_repo.Root, _cfg).Single();
        var asked = 0;
        var built = 0;
        var pub = new Publisher(_repo.Root, _cfg, "steamcmd", "modder", Path.Combine(_repo.Root, "_tmp"))
        {
            RebuildStaleDlls = withoutAsking,
            UploadStaleDlls = (_, _, canRebuild) => { asked++; Assert.True(canRebuild); return StaleDllChoice.Rebuild; },
            Rebuilder = (dir, _, _) =>
            {
                built++;
                Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow", "Alpha.Fresh16");
                Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow", "Alpha.Fresh17");
                return Task.FromResult(true);
            },
        };

        var r = await pub.RunAsync(mod, false, CancellationToken.None);

        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, built);
        Assert.Equal(withoutAsking ? 0 : 1, asked);
    }

    [Fact]
    public async Task A_rebuild_that_fails_or_does_not_help_stops_the_upload()
    {
        Mod();
        _repo.Write("Alpha/Source/Alpha.csproj", "<Project/>");
        Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        var mod = ModScanner.Scan(_repo.Root, _cfg).Single();
        Publisher With(bool ok, List<bool> offered) => new(_repo.Root, _cfg, "steamcmd", "modder", Path.Combine(_repo.Root, "_tmp"))
        {
            UploadStaleDlls = (_, _, canRebuild) => { offered.Add(canRebuild); return StaleDllChoice.Rebuild; },
            Rebuilder = (_, _, _) => Task.FromResult(ok),
        };

        var failed = await With(false, new()).RunAsync(mod, false, CancellationToken.None);
        Assert.False(failed.Ok);
        Assert.StartsWith("The rebuild failed", failed.Message);

        var offered = new List<bool>();
        var still = await With(true, offered).RunAsync(mod, false, CancellationToken.None); // "built", but the DLL still lacks the tab
        Assert.False(still.Ok);
        Assert.StartsWith("The DLLs are still out of date after rebuilding: RimWorld 1.6", still.Message);
        Assert.Equal(new[] { true, false }, offered); // never offered twice
    }

    [Fact]
    public async Task Uploading_from_a_branch_rebuilds_that_branch_whatever_is_checked_out()
    {
        // Upload from "main" while another branch with other code is checked out: main's own code is built, in a checkout
        // of its own, and those DLLs are packaged; the working folder is left alone.
        Mod();
        _repo.Write("Alpha/Source/Alpha.csproj", "<Project/>");
        _repo.Write("Alpha/Source/Comp.cs", "// main");
        _repo.Write(".gitignore", "*.dll\n");
        void Git(params string[] a) => GitOps.Run(_repo.Root, a);
        Git("init", "-q", "-b", "main");
        Git("add", "-A");
        Git("-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-m", "init");
        Git("checkout", "-q", "-b", "other");
        _repo.Write("Alpha/Source/Comp.cs", "// other");
        Git("-c", "user.email=t@t", "-c", "user.name=t", "commit", "-q", "-am", "other");
        var oldDll = Dll("Alpha/1.6/Assemblies/Alpha.dll", "Alpha.CompProperties_Glow");
        Dll("Alpha/1.7/Assemblies/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow");
        var before = File.ReadAllBytes(oldDll);
        var mod = ModScanner.Scan(_repo.Root, _cfg).Single();
        string? builtIn = null;
        var pub = new Publisher(_repo.Root, _cfg, "steamcmd", "modder", Path.Combine(_repo.Root, "_tmp"))
        {
            GitRef = "main",
            RebuildStaleDlls = true,
            Rebuilder = (dir, _, _) =>
            {
                builtIn = File.ReadAllText(Path.Combine(dir, "Source", "Comp.cs"));
                foreach (var v in new[] { "1.6", "1.7" })
                {
                    var target = Path.Combine(dir, v, "Assemblies", "Alpha.dll");
                    File.Copy(Dll($"_fresh/{v}/Alpha.dll", "Alpha.MainTabWindow_Alpha", "Alpha.CompProperties_Glow", "Alpha.Fresh" + v.Replace(".", "")), target.Also(Directory.CreateDirectory));
                }
                return Task.FromResult(true);
            },
        };
        PackageReport? last = null;
        pub.Packaged += (_, r) => last = r;

        var r = await pub.RunAsync(mod, false, CancellationToken.None);

        Assert.True(r.Ok, r.Message);
        Assert.Equal("// main", builtIn);
        Assert.Equal(before, File.ReadAllBytes(oldDll)); // the working folder's DLL is untouched
        Assert.DoesNotContain(GitOps.Run(_repo.Root, "worktree", "list").output.Split('\n'), l => l.Contains("steamcmd_helper_build_"));
        Assert.NotNull(last);
    }

    [Fact]
    public void A_failed_rebuild_says_what_to_install()
    {
        Assert.Contains("dotnet is not installed", ModRebuild.Explain("Source/A.csproj", 9009, new[] { "'dotnet' is not recognized as an internal or external command," }));
        var sdk = ModRebuild.Explain("Source/A.1.7.csproj", 1, new[] { "error NETSDK1045: The current .NET SDK does not support targeting .NET 10.0.  Either target .NET 8.0 or lower, or use a version of the .NET SDK that supports .NET 10.0." });
        Assert.Contains("it targets .NET 10.0, which the .NET SDK on this PC is too old to build. Install the .NET 10.0 SDK", sdk);
        Assert.StartsWith("The rebuild of Source/A.csproj failed (exit code 1)", ModRebuild.Explain("Source/A.csproj", 1, new[] { "Comp.cs(3,1): error CS1002: ; expected" }));
    }

    [Fact]
    public void The_command_line_takes_the_stale_dll_options_for_upload_only()
    {
        Assert.True(Cli.Parse(new[] { "upload", "Alpha", "--allow-stale-dlls" }).AllowStaleDlls);
        Assert.True(Cli.Parse(new[] { "upload", "Alpha", "--rebuild-stale-dlls" }).RebuildStaleDlls);
        Assert.Equal("--allow-stale-dlls and --rebuild-stale-dlls only go with \"upload\".", Cli.Parse(new[] { "lint", "--rebuild-stale-dlls" }).Error);
    }
}

static class PathTestExtensions
{
    /// <summary>Makes the file's folder, then returns the path.</summary>
    public static string Also(this string path, Func<string, DirectoryInfo> makeDir) { makeDir(Path.GetDirectoryName(path)!); return path; }
}
