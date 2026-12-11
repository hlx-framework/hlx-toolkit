namespace HLX.GamelibGenerator;

// Type string to emit, plus (on a Dynamic fallback) a reason surfaced as a trailing
// comment so "erased on purpose" is distinguishable from "generator gave up".
//
// IsNativeAbstract flags a real hl.Abstract<"name"> (see HaxeTypeMapper's AbstractType
// case) - a Dynamic value carrying this kind can't be cast to it directly across compiled
// modules (HashLink's hl_same_type compares abstracts by abs_name POINTER identity, which
// two independently-compiled modules never share even for the same name - see
// HlxRuntime.resolveAbstract's own comment for the full mechanism). HxEmitter checks this
// flag to route every read of such a field/return through HlxRuntime.resolveAbstract
// instead of a raw reflection return, which would otherwise compile clean and crash at
// first access.
internal readonly record struct MappedType(string HaxeType, string? FallbackReason, bool IsNativeAbstract = false)
{
    public static implicit operator string(MappedType m) => m.HaxeType;
}

// An ordinary instance field, always emitted as (get, set) - HL bytecode has no
// const/readonly marker to justify (get, never). HasRealGetter/HasRealSetter: a real
// compiled get_/set_ proto (e.g. h2d.Object.set_x, which also flips posChanged = true)
// gets routed through resolveMember/callResolved instead of raw field reflection, to
// preserve that side effect.
internal sealed class GameField
{
    public required string Name;
    public required MappedType Type;
    public bool HasRealGetter;
    public bool HasRealSetter;
}

internal sealed class GameMethod
{
    public required string Name;
    public required bool IsStatic;
    // Parameter names are synthesized (a0, a1, ...) - HL function types carry argument
    // TYPES only, no source names.
    public required IReadOnlyList<MappedType> Params;
    public required MappedType Return;
}

// A companion-type field with no Bindings entry - a plain static DATA field (vs.
// GameMethod's IsStatic=true, a static FUNCTION). Static-side twin of GameField:
// a real compiled static property (e.g. ui.Options.set_resolution) shows up as both
// this data field and a separately bound set_/get_ companion field.
internal sealed class GameStaticField
{
    public required string Name;
    public required MappedType Type;
    public bool HasRealGetter;
    public bool HasRealSetter;
}

// The real constructor findex, recovered via ConstructorCollector's bytecode scan.
// Params excludes the implicit receiver, same as GameMethod's instance methods.
internal sealed class GameConstructor
{
    public required int Findex;
    public required IReadOnlyList<MappedType> Params;
}

internal sealed class GameClass
{
    public required string FullName;   // real, dotted HL/Haxe name, e.g. "ui.MenuUI"
    public required int TypeIndex;
    public List<GameField> Fields { get; } = [];
    public List<GameMethod> Methods { get; } = [];
    public List<GameStaticField> StaticFields { get; } = [];
    public List<string> Notes { get; } = []; // skipped-member reasons, kept for reporting
    public GameConstructor? Constructor;

    // Direct ancestor's full name, set only when it also gets a generated wrapper
    // (see ClassCollector.ResolveGeneratedParent). Null means HxEmitter falls back
    // to plain `abstract X(Dynamic)` instead of chaining via @:forward.
    public string? ParentFullName;

    // The name HlxRuntime.resolveType(...) must resolve against the HOST process at
    // runtime - almost always the same as FullName (an ordinary game class's wrapper is
    // emitted under its own real bytecode name). Differs for std wrappers (see
    // Program.cs's std wrapper rename step, run right after ClassCollector/EnumCollector's
    // CollectAll): FullName is the wrapper's own Haxe module path
    // ("hlx.std.haxe.ds.StringMap", needed so it doesn't collide with a mod's real
    // `haxe.ds.StringMap` import), but the host only knows the real name
    // ("haxe.ds.StringMap") - resolving the wrapper's own fake name against the host
    // returns null (confirmed live: "resolve_member_by_name: called with null
    // type/name", cascading into a null-access crash). Null means "same as FullName".
    public string? RuntimeTypeName;


    public string ShortName => Naming.ShortName(FullName);
    public string Package => Naming.PackageOf(FullName);
}

// One HL enum constructor. Index matches its position in EnumType.Constructs, the
// same position Type.enumIndex() reads at runtime - so isXxx() compares by index, never by name.
internal sealed class GameEnumConstructor
{
    public required string Name;
    public required int Index;
    public required IReadOnlyList<MappedType> ParamTypes;
    // Bytecode v7 names each parameter; null per entry when unnamed or on older
    // bytecode (the emitter then falls back to a positional name).
    public IReadOnlyList<string?> ParamNames = [];
}

internal sealed class GameEnum
{
    public required string FullName;   // real, dotted HL/Haxe name, e.g. "ui.MenuState"
    public required int TypeIndex;
    public List<GameEnumConstructor> Constructors { get; } = [];
    public List<string> Notes { get; } = []; // skipped-member reasons, kept for reporting

    // See GameClass.RuntimeTypeName - same std-wrapper concern applies to enums.
    public string? RuntimeTypeName;

    public string ShortName => Naming.ShortName(FullName);
    public string Package => Naming.PackageOf(FullName);
}

// A collapsed @:generic monomorphization group - one emitted `abstract Base<T>`
// standing in for N structurally-identical concrete ObjectTypes that only differ in
// the type(s) substituted at the positions carrying the type parameter.
internal sealed class GenericGroup
{
    public required string FullName; // package + base short name, e.g. "hxbit.Weak"
    public List<GameField> Fields { get; } = [];
    public List<GameMethod> Methods { get; } = [];
    public required IReadOnlyList<string> Instantiations; // real concrete class names collapsed into this group

    public string ShortName => Naming.ShortName(FullName);
    public string Package => Naming.PackageOf(FullName);
}
