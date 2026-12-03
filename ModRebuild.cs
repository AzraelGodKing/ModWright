using System.Text.RegularExpressions;

namespace SteamCmdHelper;

/// <summary>
/// Rebuilds a mod whose DLLs <see cref="BuiltDllCheck"/> found out of date: "dotnet build -c Release" on each project
/// under its Source folder. RimWorld projects write straight into their version's Assemblies folder (OutputPath), so
/// the next package has the new DLLs.
/// </summary>
public static class ModRebuild
{
    static readonly Regex Framework = new(@"does not support targeting \.NET (\d+(\.\d+)?)", RegexOptions.IgnoreCase);

    /// <summary>Builds every project under the mod's Source. True when all of them built; otherwise says why and stops at the first that failed.</summary>
    public static async Task<bool> RunAsync(string modDir, Action<string> say, CancellationToken ct)
    {
        var projects = BuiltDllCheck.Projects(modDir);
        if (projects.Count == 0) { say("Nothing to rebuild: the mod has no project under Source."); return false; }
        foreach (var project in projects)
        {
            var rel = Path.GetRelativePath(modDir, project).Replace('\\', '/');
            say("Rebuilding " + rel + "...");
            var output = new List<string>();
            int code;
            try
            {
                code = await BuildStep.RunAsync(Path.GetDirectoryName(project)!, $"dotnet build \"{Path.GetFileName(project)}\" -c Release -nologo -v q",
                    l => { lock (output) output.Add(l); say("    " + l); }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { say($"Could not start the rebuild of {rel}: {e.Message}."); return false; }
            if (code == 0) continue;
            List<string> lines;
            lock (output) lines = output.ToList();
            say(Explain(rel, code, lines));
            return false;
        }
        say("Rebuilt " + string.Join(", ", projects.Select(p => Path.GetFileName(p))) + ".");
        return true;
    }

    /// <summary>Why a rebuild failed, in words that say what to do: no dotnet, an SDK too old for the project, or a build error.</summary>
    public static string Explain(string project, int exitCode, IReadOnlyList<string> output)
    {
        if (exitCode is 9009 or 127 || output.Any(l => l.Contains("'dotnet' is not recognized") || l.Contains("dotnet: not found")))
            return $"Could not rebuild {project}: dotnet is not installed on this PC. Install the .NET SDK from https://dotnet.microsoft.com/download, then upload again.";
        if (output.Select(l => Framework.Match(l)).FirstOrDefault(m => m.Success) is { } m)
            return $"Could not rebuild {project}: it targets .NET {m.Groups[1].Value}, which the .NET SDK on this PC is too old to build. " +
                   $"Install the .NET {m.Groups[1].Value} SDK from https://dotnet.microsoft.com/download, then upload again.";
        return $"The rebuild of {project} failed (exit code {exitCode}), so nothing was uploaded. The build errors are above.";
    }
}
