using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Module emission: the mapping from a parsed module back to Haxe source.
/// <para>
/// The properties asserted here are the ones a downstream recompile depends on,
/// so most are checked on emitted files rather than on a type expression alone -
/// a shape that renders correctly but is never declared is still broken output.
/// </para>
/// </summary>
public class ModuleEmitterTests
{
    private static HlModule Module(params HlType[] types) => new(
        new HlHeader(4, HlFeatureFlags.None),
        [], [], [], [],
        [.. types],
        [], [], [], [], 0, []);

    private static IReadOnlyList<(string Path, string Source)> Emit(params HlType[] types) =>
        ModuleEmitter.EmitAll(Module(types)).ToList();

    private static ObjectType Class(string name, ImmutableArray<HlField> fields = default) => new(
        name, null, 0, fields.IsDefault ? [] : fields, [], []);

    private static HlType I32 => new PrimitiveType(PrimitiveKind.I32);

    // --- virtual types --------------------------------------------------------
    //
    // A virtual type has no name in the bytecode. Haxe spells one as a structural
    // type, which inlines everywhere - except where the shape recurses through
    // itself, which no finite inline can express.

    [Fact]
    public void VirtualType_BecomesAnInlineStructuralType()
    {
        var virt = new VirtualType([new HlField("x", 0)]);

        Assert.Equal("{ x: Int }", ModuleEmitter.HaxeType(Module(I32, virt), 1));
    }

    [Fact]
    public void RecursiveVirtualType_IsBrokenWithAnAliasDeclaredBesideItsUser()
    {
        // Types[0] is the shape, and its only field points back at index 0.
        var virt = new VirtualType([new HlField("next", 0)]);
        var host = Class("pkg.Host", [new HlField("payload", 0)]);

        string source = Emit(virt, host).Single(e => e.Path == "pkg/Host.hx").Source;

        // The outermost occurrence still inlines - only the point where the shape
        // refers back to itself needs a name.
        Assert.Contains("payload:{ next: RecursiveShape_", source, StringComparison.Ordinal);

        // The alias is declared in the file that uses it, not in the root package:
        // Haxe resolves a typedef within the declaring module, so one parked
        // elsewhere would not resolve from `pkg`.
        Assert.Contains("typedef RecursiveShape_", source, StringComparison.Ordinal);

        // And the alias terminates in a reference rather than another level of
        // nesting, which is the failure that produced an 83 MB single line.
        Assert.Contains("= { next: RecursiveShape_", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RecursiveAliasName_IsStableForTheSameShape()
    {
        // The name is derived from the shape, so the declaration and the references
        // have to agree without either one being able to see the other.
        // Types[0] is a shape whose field points back at itself; the two hosts then
        // reference that same shape from different packages.
        var a = new VirtualType([new HlField("next", 0)]);
        var hostA = Class("pkg.A", [new HlField("payload", 0)]);
        var hostB = Class("pkg.B", [new HlField("payload", 0)]);

        var emitted = Emit(a, hostA, hostB);

        string nameA = AliasIn(emitted, "pkg/A.hx");
        string nameB = AliasIn(emitted, "pkg/B.hx");
        Assert.Equal(nameA, nameB);
    }

    [Fact]
    public void DistinctRecursiveShapes_DoNotShareAnAlias()
    {
        // The name is a hash of the shape, so two shapes that merely look alike must
        // not collide into one declaration that neither of them actually has.
        // Type 0 recurses into itself; types 1 and 2 recurse into each other. Same
        // arity, same field name, different shape - so the two aliases must differ.
        var self = new VirtualType([new HlField("next", 0)]);
        var mutual = new VirtualType([new HlField("other", 2)]);
        var pair = new VirtualType([new HlField("other", 1)]);
        var hostSelf = Class("pkg.Self", [new HlField("payload", 0)]);
        var hostMutual = Class("pkg.Mutual", [new HlField("payload", 1)]);

        var emitted = Emit(self, mutual, pair, hostSelf, hostMutual);

        Assert.NotEqual(AliasIn(emitted, "pkg/Self.hx"), AliasIn(emitted, "pkg/Mutual.hx"));
    }

    /// <summary>The alias name declared by a file that breaks a recursive shape.</summary>
    private static string AliasIn(IReadOnlyList<(string Path, string Source)> emitted, string path)
    {
        string source = emitted.Single(e => e.Path == path).Source;
        int at = source.IndexOf("typedef RecursiveShape_", StringComparison.Ordinal);
        Assert.True(at >= 0, $"no alias declared in {path}");
        int end = source.IndexOf('_', at + "typedef RecursiveShape_".Length);
        return source[at..end];
    }

    [Fact]
    public void VirtualTypeInAField_DoesNotLeakIntoTheRootPackage()
    {
        // A typedef emitted as its own root-package file is unreachable from `pkg`,
        // so every alias has to travel with the declaration that introduced it.
        var virt = new VirtualType([new HlField("next", 0)]);

        var emitted = Emit(virt, Class("pkg.Host", [new HlField("payload", 0)]));

        Assert.DoesNotContain(emitted, e => !e.Path.Contains('/'));
    }

    // --- paths ----------------------------------------------------------------

    [Theory]
    [InlineData("pkg.Type", "pkg/Type.hx")]
    [InlineData("pkg.sub.Type", "pkg/sub/Type.hx")]
    [InlineData("Type", "Type.hx")]
    public void PathFor_MirrorsThePackageStructure(string qualified, string expected) =>
        Assert.Equal(expected, ModuleEmitter.PathFor(qualified));

    [Fact]
    public void PathFor_TruncatesAnUnwritableName()
    {
        // Haxe mangles anonymous types by concatenating their whole signature, which
        // for a closure-heavy one runs to several hundred characters. Haxe requires
        // the file name to match the type, so an unbounded name cannot be written.
        string mangled = "anon_" + new string('x', 400);

        string path = ModuleEmitter.PathFor(mangled);

        Assert.True(Path.GetFileName(path).Length <= 128, $"file name too long: {path.Length}");
        // Capitalized on the way out: Haxe rejects a type name that starts lowercase,
        // and the file name has to match the type.
        Assert.StartsWith("Anon_", path, StringComparison.Ordinal);
    }

    [Fact]
    public void PathFor_BoundsEveryPathSegment()
    {
        // The package segments carry the same risk as the file name.
        string qualified = new string('p', 300) + "." + new string('T', 300);

        string path = ModuleEmitter.PathFor(qualified);

        Assert.All(path.Split('/'), s => Assert.True(s.Length <= 128, $"segment too long: {s.Length}"));
    }

    [Fact]
    public void PathFor_IsTheSamePathTheDeclarationClaims()
    {
        // Haxe resolves a type by its path, so the package declared in the file and
        // the directory it was written to have to agree exactly.
        string qualified = "pkg._Data.Type";

        string path = ModuleEmitter.PathFor(qualified);
        string declaration = ModuleEmitter.PackageDeclaration(qualified);
        string directory = path[..(path.Length - "/Type.hx".Length)];

        Assert.Equal("pkg._data", declaration);
        Assert.Equal("pkg/_data", directory);
    }

    [Theory]
    [InlineData("dx_resource", "Dx_resource")]
    [InlineData("fmt_mp3", "Fmt_mp3")]
    [InlineData("Already", "Already")]
    public void LowercaseTypeNames_AreCapitalizedEverywhere(string qualified, string expected)
    {
        // The bytecode carries module types with mangled lowercase names. Haxe
        // rejects a type name that starts lowercase, and it matches a type to its
        // file by name - so the declaration, the reference and the path all have
        // to go through the same transform or they stop referring to each other.
        Assert.Equal(expected, ModuleEmitter.HaxeTypeName(qualified));
        Assert.Equal(expected + ".hx", ModuleEmitter.PathFor(qualified));
        Assert.Equal(expected, ModuleEmitter.HaxeType(Module(Class(qualified)), 0));
    }

    [Fact]
    public void UnlinkedGlobal_IsDeclaredRatherThanLeftNamingNothing()
    {
        // `GlobalNames` returns the synthesised name `g7` - a string, not null -
        // for a slot no type claims, so the emitter has to recognise the shape and
        // declare it. Without that the reference resolves to nothing.
        var fn = new HlFunction(new FunctionType([], 1), 0,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32)],
            [new HlInstruction(HlOpcode.GetGlobal, [0, 7], 0),
             new HlInstruction(HlOpcode.Ret, [0], 1)],
            [], []);

        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void),
             new ObjectType("pkg.Host", null, 0, [], [new HlProto("run", 0, -1)], [])],
            [], [fn], [0, 0], [], 0, []);

        string source = ModuleEmitter
            .EmitAll(module).Single(e => e.Path.EndsWith("Host.hx", StringComparison.Ordinal)).Source;

        Assert.Contains("g7", source, StringComparison.Ordinal);
        Assert.Contains("public static var g7:", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("haxe.io.Bytes.toHex", "haxe.io.Bytes.toHex")]
    [InlineData("haxe.crypto.Sha1.encode", "haxe.crypto.Sha1.encode")]
    [InlineData("haxe.crypto.Base64.decode", "haxe.crypto.Base64.decode")]
    [InlineData("mpman.net.AsyncSocket.startServer", "mpman.net.AsyncSocket.startServer")]
    [InlineData("bare", "bare")]
    [InlineData("std.math_sqrt", "Math.sqrt")]
    [InlineData("std.math_cos", "Math.cos")]
    [InlineData("std.string_compare", "StringTools.compare")]
    [InlineData("std.parse_int", "Std.int")]
    [InlineData("std.itos", "Std.string")]
    [InlineData("std.alloc_bytes", "haxe.io.Bytes.alloc")]
    public void MemberPath_KeepsThePackageAndTheOwningType(string member, string expected) =>
        Assert.Equal(expected, ModuleEmitter.MemberPath(member));

    [Theory]
    [InlineData("haxe.io.Bytes", "haxe.io.Bytes")]
    [InlineData("haxe.ds.IntMap", "haxe.ds.IntMap<Dynamic>")]
    [InlineData("haxe.ds.StringMap", "haxe.ds.StringMap<String>")]
    [InlineData("hxbit.NetworkHost", "hxbit.NetworkHost")]
    [InlineData("mpman.net.AsyncSocket", "mpman.net.AsyncSocket")]
    [InlineData("dynobj", "Dynamic")]
    public void TypeReference_KeepsTheQualifierAndSuppliesTypeArguments(
        string qualified, string expected) => Assert.Equal(expected, ModuleEmitter.TypeReference(qualified));

    [Fact]
    public void AnonymousClosure_IsWrittenInlineWhereItIsUsed()
    {
        // `run` is a proto at findex 5 and resolves by name. The body instead takes
        // a static closure of findex 9 - a function no type declares.
        var host = new HlFunction(new FunctionType([], 1), 5,
            [new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.Void)],
            [new HlInstruction(HlOpcode.StaticClosure, [0, 9], 0),
             new HlInstruction(HlOpcode.Ret, [0], 1)],
            [], []);

        var closure = new HlFunction(new FunctionType([0], 1), 9,
            [new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.Void)],
            [new HlInstruction(HlOpcode.Ret, [0], 0)], [new HlDebugInfo(0, 77)], []);

        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], ["Handler.hx"], [],
            [new ObjectType("haxe.io.Bytes", null, 0, [], [], []),
             new PrimitiveType(PrimitiveKind.Void),
             new ObjectType("pkg.Handler", null, 0, [],
                 [new HlProto("run", 5, -1)], [])],
            [], [host, closure], [], ["Handler.hx"], 0, []);

        string source = ModuleEmitter
            .EmitAll(module).Single(e => e.Path.EndsWith("Handler.hx", StringComparison.Ordinal)).Source;

        // Written as an arrow function where it is used - not hoisted to a
        // class-level name, and not a `null` placeholder.
        Assert.Contains("function(a0) {", source, StringComparison.Ordinal);
        Assert.DoesNotContain("closure_9", source, StringComparison.Ordinal);
        Assert.DoesNotContain("= null;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RecursiveClosure_NamesTheInnerReferenceAndDeclaresIt()
    {
        // The closure at findex 9 takes a handler and returns a closure - it
        // reaches itself, which an inline literal has no name to call.
        var host = new HlFunction(new FunctionType([], 1), 5,
            [new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.Void)],
            [new HlInstruction(HlOpcode.StaticClosure, [0, 9], 0),
             new HlInstruction(HlOpcode.Ret, [0], 1)],
            [], []);

        var closure = new HlFunction(new FunctionType([1], 1), 9,
            [new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.Void),
             new ObjectType("pkg.Handler", null, 0, [], [], [])],
            [new HlInstruction(HlOpcode.StaticClosure, [0, 9], 0),
             new HlInstruction(HlOpcode.Ret, [0], 1)],
            [], []);

        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [new PrimitiveType(PrimitiveKind.Void),
             new ObjectType("pkg.Handler", null, 0, [], [new HlProto("run", 5, -1)], [])],
            [], [host, closure], [], [], 0, []);

        string source = ModuleEmitter
            .EmitAll(module).Single(e => e.Path.EndsWith("Handler.hx", StringComparison.Ordinal)).Source;

        // The literal is inlined once, the inner reference is a name, and that name
        // is declared on the class so it resolves.
        Assert.Equal(1, source.Split("function(").Length - 1);
        Assert.Contains("closure_9", source, StringComparison.Ordinal);
        Assert.Contains("public static var closure_9:(a0: pkg.Handler) -> pkg.Handler;",
            source, StringComparison.Ordinal);
    }

    [Fact]
    public void AnonymousClosure_ReturningAFunctionType_ParenthesisesTheReturn()
    {
        // `() -> (Int, Bool) -> Void` parses as a function taking Int and returning
        // one taking Bool, so the comma lands where the parser is not expecting it.
        // A signature whose declared return type is itself a function type needs the
        // same parentheses, or the closure literal never parses.
        var host = new HlFunction(new FunctionType([], 1), 5,
            [new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.Void)],
            [new HlInstruction(HlOpcode.StaticClosure, [0, 9], 0),
             new HlInstruction(HlOpcode.Ret, [0], 1)],
            [], []);

        HlType voidT = new PrimitiveType(PrimitiveKind.Void);
        HlType i32 = new PrimitiveType(PrimitiveKind.I32);
        HlType boolT = new PrimitiveType(PrimitiveKind.Bool);
        HlType inner = new FunctionType([2, 3], 0);

        // Self-referential, so a declaration carrying its signature is emitted -
        // and that declared return type is what has to be parenthesised.
        var closure = new HlFunction(new FunctionType([], 4), 9,
            [voidT, voidT, voidT, i32, boolT],
            [new HlInstruction(HlOpcode.StaticClosure, [0, 9], 0),
             new HlInstruction(HlOpcode.Ret, [0], 0)], [], []);

        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [voidT, new ObjectType("pkg.Handler", null, 0, [], [new HlProto("run", 5, -1)], []),
             i32, boolT, inner],
            [], [host, closure], [], [], 0, []);

        string source = ModuleEmitter
            .EmitAll(module).Single(e => e.Path.EndsWith("Handler.hx", StringComparison.Ordinal)).Source;

        Assert.Contains("-> ((Int, Bool) -> Void);", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(5, "closure_5")]
    [InlineData(43344, "closure_43344")]
    public void AnonymousFunctionName_IsDerivedFromTheFindex(int findex, string expected) =>
        Assert.Equal(expected, ModuleEmitter.AnonymousFunctionName(findex));

    [Theory]
    [InlineData("S.x", "S_x")]
    [InlineData("a.b.c", "a_b_c")]
    [InlineData("this$0", "this_0")]
    [InlineData("plain", "plain")]
    public void Identifier_ReducesADottedNameToASingleIdentifier(string name, string expected) =>
        Assert.Equal(expected, ModuleEmitter.Identifier(name));

    [Fact]
    public void Identifier_ReplacesCharactersHaxeRejectsInAFieldName()
    {
        // `$` is legal in a Haxe identifier but not as a field name, in a class body
        // or in an anonymous structure alike.
        Assert.Equal("__cdbtype", ModuleEmitter.Identifier("_$cdbtype"));
        Assert.Equal("class_", ModuleEmitter.Identifier("class"));
    }

    [Fact]
    public void FunctionTypeReturningAFunctionType_IsParenthesised()
    {
        // Bare, `() -> (Int, Bool) -> Void` parses as a function taking Int and
        // returning one taking Bool, so the comma lands where the parser is not
        // expecting one.
        HlType voidType = new PrimitiveType(PrimitiveKind.Void);
        HlType i32 = new PrimitiveType(PrimitiveKind.I32);
        HlType boolType = new PrimitiveType(PrimitiveKind.Bool);

        // 0=void 1=i32 2=bool 3=(Int,Bool)->Void 4=()->((Int,Bool)->Void)
        var inner = new FunctionType([1, 2], 0);
        var outer = new FunctionType([], 3);
        var module = Module(voidType, i32, boolType, inner, outer);

        Assert.Equal("(Int, Bool) -> Void", ModuleEmitter.HaxeType(module, 3));
        Assert.Equal("() -> ((Int, Bool) -> Void)", ModuleEmitter.HaxeType(module, 4));

        // A single-argument inner type needs no parentheses to stay unambiguous.
        var inner1 = new FunctionType([1], 0);
        Assert.Equal("(Int) -> Void", ModuleEmitter.HaxeType(Module(voidType, i32, inner1), 2));
    }

    // --- skipping -------------------------------------------------------------

    [Fact]
    public void StandardLibraryRootTypes_AreNotEmitted()
    {
        // The bytecode carries its own copy of String and friends. Redeclaring them
        // would collide with what Haxe already provides.
        var emitted = Emit(Class("String"), Class("pkg.Real"));

        Assert.DoesNotContain(emitted, e => e.Path.StartsWith("String", StringComparison.Ordinal));
        Assert.Contains(emitted, e => e.Path == "pkg/Real.hx");
    }

    [Fact]
    public void StandardLibraryMatch_IsCaseInsensitive()
    {
        // The game module carries both `EReg` and `ereg`. Matching only one casing
        // lets the other through, and the two then collide on a case-insensitive
        // filesystem even though their paths differ as strings.
        var emitted = Emit(Class("EReg"), Class("ereg"), Class("pkg.Real"));

        Assert.DoesNotContain(emitted, e => e.Path.Contains("Reg", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(emitted, e => e.Path == "pkg/Real.hx");
    }

    [Fact]
    public void SkippedPackages_AreNotEmitted()
    {
        var emitted = Emit(Class("haxe.Something"), Class("hl.Gc"), Class("pkg.Real"));

        Assert.Single(emitted);
        Assert.Equal("pkg/Real.hx", emitted[0].Path);
    }

    [Fact]
    public void SkipStandardLibraryOff_EmitsTheRootTypes()
    {
        var emitted = ModuleEmitter
            .EmitAll(Module(Class("String")), new EmitOptions { SkipStandardLibrary = false })
            .ToList();

        Assert.Contains(emitted, e => e.Path == "String.hx");
    }

    [Fact]
    public void PackageFilter_RestrictsOutputToOneSubtree()
    {
        var emitted = ModuleEmitter
            .EmitAll(
                Module(Class("pkg.Keep"), Class("pkg.sub.KeepToo"), Class("pkg.other.Drop"), Class("elsewhere.Drop")),
                new EmitOptions { PackageFilter = "pkg" })
            .Select(e => e.Path)
            .OrderBy(p => p, StringComparer.Ordinal);

        Assert.Equal(["pkg/Keep.hx", "pkg/other/Drop.hx", "pkg/sub/KeepToo.hx"], emitted);
    }

    // --- declaration order ----------------------------------------------------
    //
    // Both orders are load-bearing and preserved exactly, because the rest of the
    // toolkit depends on them.

    [Fact]
    public void Fields_AreEmittedInTableOrder()
    {
        // Slot order is what the bytecode says it is - the generated gamelib
        // addresses fields by index, so a reordering silently repoints every access.
        var host = Class("pkg.Host", [new HlField("zebra", 0), new HlField("apple", 0), new HlField("mango", 0)]);

        AssertInOrder(Emit(host), "pkg/Host.hx", "zebra", "apple", "mango");
    }

    [Fact]
    public void EnumConstructors_AreEmittedInTableOrder()
    {
        // EnumIndex has to keep yielding the value the bytecode compares against.
        var e = new EnumType("pkg.Color", 0,
        [
            new HlEnumConstruct("Greeen", []),
            new HlEnumConstruct("Bleu", []),
            new HlEnumConstruct("Reed", []),
        ]);

        AssertInOrder(Emit(e), "pkg/Color.hx", "Greeen", "Bleu", "Reed");
    }

    [Fact]
    public void EnumConstructorParameters_UseBytecodeV7Names()
    {
        var e = new EnumType("pkg.Color", 0,
        [
            new HlEnumConstruct("Rgb", [0, 0]) { ParamNames = [2, 3] },
        ]);
        var module = new HlModule(
            new HlHeader(7, HlFeatureFlags.None),
            [], [], ["pkg.Color", "Rgb", "hue", "sat"], [],
            [new PrimitiveType(PrimitiveKind.I32), e],
            [], [], [], [], 0, []);

        string source = ModuleEmitter.EmitAll(module).Single(x => x.Path == "pkg/Color.hx").Source;
        Assert.Contains("Rgb(hue: Int, sat: Int)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EnumConstructorParameters_FallBackToPositionalWhenUnnamedOrDuplicated()
    {
        var e = new EnumType("pkg.Color", 0,
        [
            new HlEnumConstruct("Rgb", [0, 0]) { ParamNames = [2, 2] },
            new HlEnumConstruct("Hsv", [0]),
        ]);
        var module = new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [], [], ["pkg.Color", "Rgb", "hue"], [],
            [new PrimitiveType(PrimitiveKind.I32), e],
            [], [], [], [], 0, []);

        string source = ModuleEmitter.EmitAll(module).Single(x => x.Path == "pkg/Color.hx").Source;
        Assert.Contains("Rgb(hue: Int, hue_: Int)", source, StringComparison.Ordinal);
        Assert.Contains("Hsv(arg0: Int)", source, StringComparison.Ordinal);
    }

    /// <summary>Asserts the named strings appear in the file in the order given.</summary>
    private static void AssertInOrder(
        IReadOnlyList<(string Path, string Source)> emitted, string path, params string[] names)
    {
        string source = emitted.Single(e => e.Path == path).Source;
        int previous = -1;
        foreach (string name in names)
        {
            int at = source.IndexOf(name, StringComparison.Ordinal);
            Assert.True(at > previous, $"{name} is out of order in {path}");
            previous = at;
        }
    }

    // --- declarations ---------------------------------------------------------

    [Fact]
    public void EmptyClass_DeclaresItsPackageAndClass()
    {
        string source = Emit(Class("pkg.sub.Thing")).Single().Source;

        Assert.Contains("package pkg.sub;", source, StringComparison.Ordinal);
        Assert.Contains("class Thing", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Abstract_KeepsItsUnderlyingHlType()
    {
        Assert.Contains("abstract A", Emit(new AbstractType("pkg.A")).Single().Source, StringComparison.Ordinal);
    }

    // --- type expressions -----------------------------------------------------

    [Theory]
    [InlineData(PrimitiveKind.Void, "Void")]
    [InlineData(PrimitiveKind.I32, "Int")]
    [InlineData(PrimitiveKind.I64, "haxe.Int64")]
    [InlineData(PrimitiveKind.F32, "Float")]
    [InlineData(PrimitiveKind.F64, "Float")]
    [InlineData(PrimitiveKind.Bool, "Bool")]
    [InlineData(PrimitiveKind.Dyn, "Dynamic")]
    public void PrimitiveTypes_MapToTheirHaxeSpelling(PrimitiveKind kind, string expected) =>
        Assert.Equal(expected, ModuleEmitter.HaxeType(Module(new PrimitiveType(kind)), 0));

    [Fact]
    public void ArrayBytes_MapsToHlBytes()
    {
        var t = Class("hl.types.ArrayBytes.Byte");

        Assert.Equal("hl.Bytes", ModuleEmitter.HaxeType(Module(t), 0));
    }

    [Fact]
    public void OutOfRangeTypeIndex_FallsBackToDynamic()
    {
        // Type indices reach the emitter from every corner of the lowering, so one
        // that does not resolve has to render rather than throw.
        Assert.Equal("Dynamic", ModuleEmitter.HaxeType(Module(), 99));
    }

    [Fact]
    public void HlTypes_KeepTheirQualifierBecauseHlIsNotEmitted()
    {
        // `hl` is filtered out of emission, so its types are referenced rather than
        // declared and need the qualifier that finds them in the standard library.
        Assert.Equal("hl.Gc", ModuleEmitter.HaxeType(Module(Class("hl.Gc")), 0));
    }

    // --- emission shape -------------------------------------------------------

    [Fact]
    public void EveryEmittedPath_EndsInHx()
    {
        var emitted = Emit(Class("pkg.A"), Class("pkg.sub.B"), new EnumType("pkg.C", 0, []));

        Assert.All(emitted, e => Assert.EndsWith(".hx", e.Path, StringComparison.Ordinal));
    }

    [Fact]
    public void Parallelism_ProducesTheSameSetAsSequential()
    {
        var types = Enumerable.Range(0, 40)
            .Select(i => Class($"pkg.Type{i}", [new HlField("f", 0)]))
            .Append<HlType>(I32)
            .ToArray();

        var sequential = Emit(types).Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal);
        var parallel = ModuleEmitter
            .EmitAll(Module(types), new EmitOptions { Parallelism = 4 })
            .Select(e => e.Path)
            .OrderBy(p => p, StringComparer.Ordinal);

        Assert.Equal(sequential, parallel);
    }

    [Fact]
    public void EmittingTheSameModuleTwice_GivesTheSameResult()
    {
        // Emission used to carry the virtual-type naming state in static fields, so
        // a second run over a different module saw the first run's names.
        var first = Emit(new VirtualType([new HlField("n", 0)]), Class("pkg.A", [new HlField("next", 0)]));
        var second = Emit(new VirtualType([new HlField("n", 0)]), Class("pkg.A", [new HlField("next", 0)]));

        Assert.Equal(first.Select(e => (e.Path, e.Source)), second.Select(e => (e.Path, e.Source)));
    }
}