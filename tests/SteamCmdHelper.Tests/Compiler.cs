using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SteamCmdHelper.Tests;

/// <summary>Builds a small DLL from C# source for tests that read real metadata and IL.</summary>
static class Compiler
{
    static readonly MetadataReference[] Framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll" or "System.Collections.dll")
        .Select(p => MetadataReference.CreateFromFile(p)).ToArray();

    /// <summary>Compiles <paramref name="source"/> as assembly <paramref name="name"/> into <paramref name="path"/>, referencing the given DLLs.</summary>
    public static string Dll(string path, string name, string source, params string[] references)
    {
        var compilation = CSharpCompilation.Create(name, new[] { CSharpSyntaxTree.ParseText(source) },
            Framework.Concat(references.Select(r => MetadataReference.CreateFromFile(r))),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var f = File.Create(path);
        var result = compilation.Emit(f);
        if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return path;
    }
}
