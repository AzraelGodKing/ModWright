using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace SteamCmdHelper;

/// <summary>A member of another assembly that a DLL uses: "Verse.Pawn" + "get_Map" (a method, with its parameter count) or a field.</summary>
/// <param name="Assembly">The assembly it lives in, as the DLL names it ("Assembly-CSharp", "mscorlib", "UnityEngine.CoreModule").</param>
/// <param name="Type">"Namespace.Type", nested types joined with "+"; generic types by their definition ("System.Collections.Generic.List`1").</param>
/// <param name="ParamCount">The method's parameter count; -1 for a field.</param>
public sealed record UsedMember(string Assembly, string Type, string Name, int ParamCount)
{
    public bool IsField => ParamCount < 0;
    public override string ToString() => IsField ? $"{Type}.{Name}" : $"{Type}.{Name}({ParamCount} arg{(ParamCount == 1 ? "" : "s")})";
}

/// <summary>One call or field use inside a method of the DLL, with the first text constant loaded for it.</summary>
/// <param name="In">The method it is in, as "Type.Method".</param>
/// <param name="FirstString">The first <c>ldstr</c> since the previous call in the same method, if any: for a call that
/// takes text, its first text argument (a Scribe label, for one, rather than the default value after it).</param>
public sealed record MemberUse(string In, UsedMember Member, string? FirstString);

/// <summary>A method a DLL defines, by type and name with its parameter count and names.</summary>
public sealed record DefinedMethod(string Type, string Name, IReadOnlyList<string> Params);

/// <summary>
/// What a .NET DLL holds and uses, read from its metadata and IL without loading it: the types and methods it defines,
/// the members of other assemblies it references, and where in its own methods each one is used. The checks that look
/// inside a mod's code (game updates, saves, Multiplayer) are all built on this.
/// </summary>
public sealed class DllScan
{
    public string Path { get; }
    public string AssemblyName { get; private set; } = "";
    public HashSet<string> Types { get; } = new(StringComparer.Ordinal);
    /// <summary>Base type of each defined type, by full name, when known ("" when it has none).</summary>
    public Dictionary<string, string> BaseTypes { get; } = new(StringComparer.Ordinal);
    /// <summary>The interfaces each defined type declares it implements, by full name.</summary>
    public Dictionary<string, List<string>> Interfaces { get; } = new(StringComparer.Ordinal);
    public List<DefinedMethod> Methods { get; } = new();
    /// <summary>Field names per type.</summary>
    public Dictionary<string, HashSet<string>> Fields { get; } = new(StringComparer.Ordinal);
    public HashSet<UsedMember> Used { get; } = new();
    public List<MemberUse> Uses { get; } = new();
    /// <summary>The assemblies the DLL references by name.</summary>
    public HashSet<string> References { get; } = new(StringComparer.OrdinalIgnoreCase);

    DllScan(string path) => Path = path;

    /// <summary>Reads <paramref name="dll"/>; null when it is not a .NET DLL or can't be read. <paramref name="withIl"/> also walks every method body.</summary>
    public static DllScan? Read(string dll, bool withIl = true)
    {
        try
        {
            using var fs = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return null;
            var scan = new DllScan(dll);
            scan.Fill(pe, pe.GetMetadataReader(), withIl);
            return scan;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { return null; }
    }

    /// <summary>The methods named <paramref name="name"/> on <paramref name="type"/>.</summary>
    public IEnumerable<DefinedMethod> MethodsNamed(string type, string name) => Methods.Where(m => m.Type == type && m.Name == name);

    void Fill(PEReader pe, MetadataReader md, bool withIl)
    {
        AssemblyName = md.IsAssembly ? md.GetString(md.GetAssemblyDefinition().Name) : System.IO.Path.GetFileNameWithoutExtension(Path);
        foreach (var h in md.AssemblyReferences) References.Add(md.GetString(md.GetAssemblyReference(h).Name));
        foreach (var th in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(th);
            var name = TypeName(md, th);
            Types.Add(name);
            BaseTypes[name] = t.BaseType.IsNil ? "" : TypeName(md, t.BaseType) ?? "";
            Interfaces[name] = t.GetInterfaceImplementations().Select(i => TypeName(md, md.GetInterfaceImplementation(i).Interface)).OfType<string>().ToList();
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fh in t.GetFields()) fields.Add(md.GetString(md.GetFieldDefinition(fh).Name));
            Fields[name] = fields;
            foreach (var mh in t.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                var ps = new List<string>();
                foreach (var ph in m.GetParameters())
                {
                    var p = md.GetParameter(ph);
                    if (p.SequenceNumber > 0) ps.Add(md.GetString(p.Name));
                }
                var count = ParamCount(md, m.Signature);
                while (ps.Count < count) ps.Add(""); // a parameter with no name row
                Methods.Add(new DefinedMethod(name, md.GetString(m.Name), ps));
            }
        }
        foreach (var h in md.MemberReferences)
            if (Member(md, h) is { } u) Used.Add(u);
        if (!withIl) return;
        foreach (var th in md.TypeDefinitions)
        {
            var typeName = TypeName(md, th);
            foreach (var mh in md.GetTypeDefinition(th).GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress == 0) continue;
                MethodBodyBlock body;
                try { body = pe.GetMethodBody(m.RelativeVirtualAddress); }
                catch (BadImageFormatException) { continue; }
                WalkIl(md, body.GetILReader(), $"{typeName}.{md.GetString(m.Name)}");
            }
        }
    }

    void WalkIl(MetadataReader md, BlobReader il, string where)
    {
        string? firstString = null;
        while (il.RemainingBytes > 0)
        {
            int code = il.ReadByte();
            if (code == 0xFE && il.RemainingBytes > 0) code = 0xFE00 | il.ReadByte();
            if (!OperandTypes.TryGetValue(code, out var operand)) return; // not IL we know; stop rather than misread
            switch (operand)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: il.ReadByte(); break;
                case OperandType.InlineVar: il.ReadInt16(); break;
                case OperandType.InlineI8 or OperandType.InlineR: il.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    var n = il.ReadInt32();
                    if (n < 0 || n > il.RemainingBytes / 4) return;
                    for (var i = 0; i < n; i++) il.ReadInt32();
                    break;
                case OperandType.InlineString:
                    var token = il.ReadInt32();
                    if (firstString == null)
                        try { firstString = md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF)); } catch (BadImageFormatException) { }
                    break;
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok:
                    var handle = MetadataTokens.EntityHandle(il.ReadInt32());
                    if (handle.Kind == HandleKind.MethodSpecification)
                        handle = md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
                    if (handle.Kind == HandleKind.MemberReference && Member(md, (MemberReferenceHandle)handle) is { } u)
                        Uses.Add(new MemberUse(where, u, firstString));
                    if (operand == OperandType.InlineMethod) firstString = null;
                    break;
                default: il.ReadInt32(); break; // InlineBrTarget, InlineI, ShortInlineR, InlineSig, InlineType
            }
        }
    }

    static readonly Dictionary<int, OperandType> OperandTypes = typeof(OpCodes).GetFields()
        .Select(f => f.GetValue(null)).OfType<OpCode>().ToDictionary(o => (int)(ushort)o.Value, o => o.OperandType);

    // ------------------------------------------------------------ names

    static UsedMember? Member(MetadataReader md, MemberReferenceHandle h)
    {
        try
        {
            var r = md.GetMemberReference(h);
            var (asm, type) = Owner(md, r.Parent);
            if (asm == null || type == null) return null;
            var name = md.GetString(r.Name);
            return r.GetKind() == MemberReferenceKind.Field ? new UsedMember(asm, type, name, -1) : new UsedMember(asm, type, name, ParamCount(md, r.Signature));
        }
        catch (BadImageFormatException) { return null; }
    }

    /// <summary>The assembly and type a member reference's parent names; (null, null) for members of the DLL itself or ones we can't place.</summary>
    static (string? Assembly, string? Type) Owner(MetadataReader md, EntityHandle parent)
    {
        switch (parent.Kind)
        {
            case HandleKind.TypeReference:
                return Reference(md, (TypeReferenceHandle)parent);
            case HandleKind.TypeSpecification:
                // A generic type (List<Pawn>): GENERICINST, CLASS or VALUETYPE, then the generic definition.
                var blob = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return (null, null);
                blob.ReadByte();
                var inner = blob.ReadTypeHandle();
                return inner.Kind == HandleKind.TypeReference ? Reference(md, (TypeReferenceHandle)inner) : (null, null);
            default:
                return (null, null);
        }
    }

    static (string? Assembly, string? Type) Reference(MetadataReader md, TypeReferenceHandle h)
    {
        var t = md.GetTypeReference(h);
        var name = md.GetString(t.Name);
        var scope = t.ResolutionScope;
        if (scope.Kind == HandleKind.TypeReference)
        {
            var (asm, outer) = Reference(md, (TypeReferenceHandle)scope);
            return (asm, outer == null ? null : outer + "+" + name);
        }
        var full = md.GetString(t.Namespace) is { Length: > 0 } ns ? ns + "." + name : name;
        return scope.Kind == HandleKind.AssemblyReference ? (md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)scope).Name), full) : (null, null);
    }

    static string? TypeName(MetadataReader md, EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)h),
        HandleKind.TypeReference => Reference(md, (TypeReferenceHandle)h).Type ?? md.GetString(md.GetTypeReference((TypeReferenceHandle)h).Name),
        HandleKind.TypeSpecification => Owner(md, h).Type,
        _ => null,
    };

    static string TypeName(MetadataReader md, TypeDefinitionHandle h)
    {
        var t = md.GetTypeDefinition(h);
        var name = md.GetString(t.Name);
        var outer = t.GetDeclaringType();
        if (!outer.IsNil) return TypeName(md, outer) + "+" + name;
        return md.GetString(t.Namespace) is { Length: > 0 } ns ? ns + "." + name : name;
    }

    static int ParamCount(MetadataReader md, BlobHandle sig)
    {
        try
        {
            var r = md.GetBlobReader(sig);
            var header = r.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method && header.Kind != SignatureKind.Property) return -1;
            if (header.IsGeneric) r.ReadCompressedInteger();
            return r.ReadCompressedInteger();
        }
        catch (BadImageFormatException) { return -1; }
    }
}

/// <summary>Reads each DLL once per change (by time and size) for checks that run again and again over the same mods.</summary>
public static class DllScanCache
{
    static readonly Dictionary<string, (DateTime Time, long Size, DllScan? Scan)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static DllScan? Get(string dll)
    {
        FileInfo fi;
        try { fi = new FileInfo(dll); if (!fi.Exists) return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        lock (Cache)
            if (Cache.TryGetValue(dll, out var c) && c.Time == fi.LastWriteTimeUtc && c.Size == fi.Length) return c.Scan;
        var scan = DllScan.Read(dll);
        lock (Cache) Cache[dll] = (fi.LastWriteTimeUtc, fi.Length, scan);
        return scan;
    }
}
