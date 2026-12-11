namespace HLX.Analysis;

/// <summary>
/// Names for a module's global slots.
/// </summary>
/// <remarks>
/// <para>
/// HashLink v4+ dropped names from the globals table - it holds type indices and
/// nothing else - so a global's original name is genuinely gone. What survives is
/// the link in the other direction: a class or enum type records the global slot that
/// holds its own value. That recovers a real name for the globals worth naming, which
/// in practice is every class, enum, and companion a module touches.
/// </para>
/// <para>
/// Everything else gets a synthesized <c>g&lt;slot&gt;</c>. That is not a loss of
/// information so much as an honest one: the slot has no name, and a stable synthetic
/// identifier is exactly what generated source needs in order to declare and
/// reference it.
/// </para>
/// </remarks>
public sealed class GlobalNames
{
    private readonly ImmutableArray<string> _names;
    private readonly ImmutableArray<bool> _linked;

    private GlobalNames(ImmutableArray<string> names, ImmutableArray<bool> linked)
    {
        _names = names;
        _linked = linked;
    }

    public static GlobalNames Build(HlModule module)
    {
        int count = module.Globals.Length;
        if (count == 0) return new GlobalNames([], []);

        // Several types can share one slot - Haxe folds an abstract's implementations
        // into a single union. Keep the alphabetically first short name, which for
        // those groups is the base type they all extend.
        var linked = new Dictionary<int, string>();

        foreach (HlType type in module.Types)
        {
            int slot;
            string full;

            switch (type)
            {
                case ObjectType o when o.GlobalValue != 0: slot = o.GlobalValue; full = o.Name; break;
                case EnumType e when e.GlobalValue != 0: slot = e.GlobalValue; full = e.Name; break;
                default: continue;
            }

            if ((uint)slot >= (uint)count) continue;

            string shortName = ShortName(full);
            if (!IsUsableIdentifier(shortName)) continue;

            if (!linked.TryGetValue(slot, out string? existing)
                || string.CompareOrdinal(shortName, existing) < 0)
                linked[slot] = shortName;
        }

        // A type could legitimately be called g1 and collide with the synthesized
        // name for slot 1. Generated source has to declare these, so make them
        // unique - but claim real type names first, so a class keeps its own name
        // and the synthetic slot yields instead.
        var used = new HashSet<string>(StringComparer.Ordinal);

        var names = new string[count];
        var wasLinked = new bool[count];

        for (int slot = 0; slot < count; slot++)
        {
            if (!linked.TryGetValue(slot, out string? name)) continue;
            names[slot] = Unique(name, used);
            wasLinked[slot] = true;
        }

        for (int slot = 0; slot < count; slot++)
        {
            if (linked.ContainsKey(slot)) continue;
            names[slot] = Unique("g" + slot, used);
        }

        return new GlobalNames([.. names], [.. wasLinked]);
    }

    private static string Unique(string preferred, HashSet<string> used)
    {
        if (used.Add(preferred)) return preferred;

        for (int suffix = 2; ; suffix++)
        {
            string candidate = preferred + "_" + suffix;
            if (used.Add(candidate)) return candidate;
        }
    }

    /// <summary>
    /// Display name for a global slot, or <c>g&lt;slot&gt;</c> when the slot could not
    /// be linked to a type.
    /// </summary>
    public string NameOf(int globalIndex) =>
        (uint)globalIndex < (uint)_names.Length ? _names[globalIndex] : "g" + globalIndex;

    /// <summary>
    /// True when the name came from a type's own link rather than being synthesized.
    /// </summary>
    public bool IsTypeLinked(int globalIndex) =>
        (uint)globalIndex < (uint)_linked.Length && _linked[globalIndex];

    private static string ShortName(string fullName)
    {
        int dot = fullName.LastIndexOf('.');
        return dot >= 0 && dot < fullName.Length - 1 ? fullName[(dot + 1)..] : fullName;
    }

    /// <summary>
    /// Whether a name can appear verbatim in generated source. Type names may carry
    /// characters that are legal in a HashLink type name but not in a Haxe
    /// identifier, and a few collide with keywords.
    /// </summary>
    private static bool IsUsableIdentifier(string name)
    {
        if (name.Length == 0) return false;
        if (!char.IsAsciiLetter(name[0]) && name[0] != '_') return false;

        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;

        return !Keywords.Contains(name);
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "any", "array", "as", "asm", "break", "case", "cast", "catch", "class",
        "continue", "default", "do", "dynamic", "else", "enum", "extern", "extends", "false",
        "final", "for", "function", "if", "implements", "import", "in", "inline", "interface",
        "is", "macro", "never", "new", "null", "package", "private", "public", "return",
        "static", "super", "switch", "this", "throw", "true", "try", "typedef", "untyped",
        "using", "var", "while", "trace", "with",
    };
}