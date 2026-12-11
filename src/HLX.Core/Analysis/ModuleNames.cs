namespace HLX.Core.Analysis;

public sealed class ModuleNames
{
    private readonly HlModule _module;
    private readonly Dictionary<int, string> _functionNames;
    private readonly Dictionary<int, string> _typeNames;

    public ModuleNames(HlModule module)
    {
        _module = module;
        _typeNames = BuildTypeNames(module);
        _functionNames = BuildFunctionNames(module);
    }

    /// <summary>
    /// Every resolved function name, keyed by findex. Only real names - callers must
    /// not pre-fill this with a fallback, or it masks the lookup for natives, whose
    /// findexes interleave with the compiled functions'.
    /// </summary>
    public IReadOnlyDictionary<int, string> FunctionNames => _functionNames;

    public string Function(int findex) =>
        _functionNames.TryGetValue(findex, out var n) ? n : $"fn#{findex}";

    public string Owner(int findex)
    {
        string label = Function(findex);
        int sep = label.IndexOf("::", StringComparison.Ordinal);
        return sep < 0 ? label : label[..sep];
    }

    // A companion and its owner are two distinct types, so lookup keeps the '$'.
    public string Type(int typeIndex)
    {
        if (!_typeNames.TryGetValue(typeIndex, out var n)) return PrimitiveName(typeIndex);
        string shortName = ShortName(n);
        return shortName.StartsWith('$') && shortName.Length > 1
            ? (PackageOf(n) is { Length: > 0 } pkg ? pkg + "." : "") + shortName[1..]
            : n;
    }

    public int? FindType(string dottedName)
    {
        foreach (var (idx, name) in _typeNames)
            if (name == dottedName) return idx;
        return null;
    }

    public int? FindFunction(string qualifiedName)
    {
        foreach (var (findex, name) in _functionNames)
            if (name == qualifiedName) return findex;
        return null;
    }

    public int? FindStaticMethod(string typeName, string methodName) =>
        FindFunction($"{typeName}::{methodName}");

    private static Dictionary<int, string> BuildTypeNames(HlModule module)
    {
        var map = new Dictionary<int, string>();
        for (int i = 0; i < module.Types.Length; i++)
        {
            string? name = module.Types[i] switch
            {
                ObjectType o => o.Name,
                EnumType e => e.Name,
                AbstractType a => a.Name,
                _ => null,
            };
            if (name is not null) map[i] = name;
        }
        return map;
    }

    private static Dictionary<int, string> BuildFunctionNames(HlModule module)
    {
        var names = new Dictionary<int, string>();

        // Natives share the findex space with compiled functions and are interleaved
        // with them, so a native findex is not "below" the function range. Seed them
        // first: a native and a function never share a findex, and every consumer
        // would otherwise have to carry its own native table.
        foreach (var native in module.Natives)
            names.TryAdd(native.FunctionIndex, $"{native.Lib}.{native.Name}");

        foreach (var type in module.Types)
        {
            if (type is not ObjectType obj) continue;

            foreach (var proto in obj.Protos)
                names.TryAdd(proto.FunctionIndex, $"{obj.Name}::{proto.Name}");

            if (obj.Bindings.Length == 0) continue;

            string? owner = OwnerFromCompanion(obj.Name);
            if (owner is null) continue;
            int ancestorFields = AncestorFieldCount(module, obj);
            foreach (var b in obj.Bindings)
            {
                names.TryAdd(b.FunctionIndex,
                    $"{owner}::{BindingName(obj.Fields, b.FieldIndex, ancestorFields)}");
            }
        }

        // Fall back to the source location for functions no type declares - array
        // literal helpers, private statics and the like. Debug info names a file and
        // line for essentially every function, so this turns a bare fn#N into
        // something that can actually be looked up in the game's source.
        foreach (var fn in module.Functions)
        {
            if (fn.DebugInfo.IsEmpty) continue;
            int fileIndex = fn.DebugInfo[0].FileIndex;
            if ((uint)fileIndex >= (uint)module.DebugFiles.Length) continue;

            names.TryAdd(fn.FunctionIndex,
                $"fn#{fn.FunctionIndex} ({SourceLocation(module, fn)})");
        }

        return names;
    }

    /// <summary>
    /// A function's <c>File.hx:line</c> from its debug info, or an empty string
    /// when the module carries none. The file:line is the only handle a reader has
    /// on an otherwise unnamed function, so it is worth exposing rather than
    /// rebuilding here.
    /// </summary>
    public static string SourceLocation(HlModule module, HlFunction fn)
    {
        if (fn.DebugInfo.IsEmpty) return "";
        int fileIndex = fn.DebugInfo[0].FileIndex;
        if ((uint)fileIndex >= (uint)module.DebugFiles.Length) return "";

        return $"{FileNameOnly(module.DebugFiles[fileIndex])}:{fn.DebugInfo[0].Line}";
    }

    // Paths are not dotted names - "hl/types/ArrayObj.hx" has to become
    // "ArrayObj.hx", which ShortName would render as "hx".
    private static string FileNameOnly(string path)
    {
        int cut = path.LastIndexOfAny(['/', '\\']);
        return cut >= 0 ? path[(cut + 1)..] : path;
    }

    private string PrimitiveName(int typeIndex) =>
        _module.Types[typeIndex] is PrimitiveType p ? p.Kind.ToString().ToLowerInvariant() : $"type#{typeIndex}";

    public static int AncestorFieldCount(HlModule module, ObjectType type)
    {
        int count = 0;
        int? cur = type.SuperIndex;
        while (cur.HasValue && (uint)cur.Value < (uint)module.Types.Length && module.Types[cur.Value] is ObjectType super)
        {
            count += super.Fields.Length;
            cur = super.SuperIndex;
        }
        return count;
    }

    public static string? OwnerFromCompanion(string name)
    {
        int dot = name.LastIndexOf('.');
        if (dot < 0) return name.StartsWith('$') ? name[1..] : null;
        string prefix = name[..dot];
        string bare = name[(dot + 1)..].TrimStart('$');
        return bare.EndsWith("_Impl_", StringComparison.Ordinal) ? prefix : prefix + "." + bare;
    }

    /// <summary>
/// The declared name of a companion binding, falling back to its position.
/// </summary>
/// <remarks>
/// <para>
/// <b>Both the declaration and every call site must use this.</b> They are
/// computed by different code — <c>BuildFunctionNames</c> for calls, the emitter
/// for declarations — and when they disagreed, every call named a member its class
/// did not declare: "has no field field_4_", 4,150 errors that read like a field
/// problem and were a naming one.
/// </para>
/// <para>
/// The slot a binding names is its index minus the inherited fields above it, but
/// that subtraction can land outside the table while the absolute index is still
/// valid. Giving up there discards a name that is sitting right there, so the
/// absolute index is tried before falling back to a placeholder.
/// </para>
/// </remarks>
public static string BindingName(
    ImmutableArray<HlField> fields, int fieldIndex, int ancestorFields)
{
    int local = fieldIndex - ancestorFields;
    if (local >= 0 && local < fields.Length) return fields[local].Name;

    // The inherited-field subtraction overran the table; the absolute slot may not.
    if ((uint)fieldIndex < (uint)fields.Length) return fields[fieldIndex].Name;

    return $"field[{fieldIndex}]";
}

public static string CompanionNameOf(string dottedName)
    {
        string shortName = ShortName(dottedName);

        // Root-package companion is `$Name`; the braced form "${Name" was a string
        // interpolation typo that never matched a real type, so every root-package
        // class silently emitted with no statics at all — `Const.hx` was seven lines
        // of `new() {}` while the gamelib lists its fields.
        return PackageOf(dottedName) is { Length: > 0 } pkg ? $"{pkg}.${shortName}" : "$" + shortName;
    }

    /// <summary>
    /// The class a companion's name denotes: the companion with its <c>$</c> removed.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="CompanionNameOf"/>. Haxe's naming is positional -
    /// the companion of <c>h3d.Engine</c> is <c>h3d.$Engine</c>, of <c>Const</c> is
    /// <c>$Const</c> - so only the short segment carries the marker and the package
    /// is already the class's own.
    /// <para>
    /// Removing the marker is what turns a read of a class-valued global back into
    /// the source's own spelling. A global holding the <c>h3d.Engine</c> class object
    /// is what <c>Engine.CURRENT = this</c> compiles to; rendering it
    /// <c>g57.CURRENT</c> named a variable the source never had.
    /// </para>
    /// </remarks>
    public static string? ClassNameOf(string companionName)
    {
        if (companionName.Length == 0) return null;

        string pkg = PackageOf(companionName);
        string shortName = ShortName(companionName);
        if (!shortName.StartsWith('$')) return null;      // not a companion

        string bare = shortName[1..];
        if (bare.Length == 0 || bare.Contains('$')) return null;

        return pkg.Length > 0 ? pkg + "." + bare : bare;
    }

    public static string ShortName(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    public static string PackageOf(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot < 0 ? "" : name[..dot];
    }
}