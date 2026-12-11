using System.Collections.Immutable;
using HLX.Core;
using HLX.Decompiler;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Globals the source never named as variables.
/// </summary>
/// <remarks>
/// <para>
/// Two kinds of global hold a value no instruction ever stores, and both came out
/// as uninitialised <c>gNNNN</c> declarations with a note claiming the slot was
/// null at runtime. Neither claim survives contact with the module.
/// </para>
/// <para>
/// A <b>string constant</b> is named by the module's constant table. In this game
/// 24,170 globals are read and none is written, and the table has exactly 24,170
/// entries. Spot-checked against use sites and exact: <c>Const.get</c> throws
/// <c>global[1282]</c> concatenated with an id, and it is
/// <c>"Invalid constant value: "</c>.
/// </para>
/// <para>
/// A <b>class reference</b> is a companion-typed slot nothing writes. That it
/// really holds the class object is read off the module rather than assumed:
/// <c>h3d/Engine.hx</c> assigns <c>g57.CURRENT = this</c>, where <c>CURRENT</c> is a
/// static of <c>Engine</c> and no instruction anywhere stores global 57 - so the
/// loader must fill it with the <c>Engine</c> class object or the game would fault
/// on startup.
/// </para>
/// </remarks>
public class InlinedGlobalTests
{
    private static HlModule BuildModule(
        ImmutableArray<int> globals, ImmutableArray<HlType> types,
        ImmutableArray<HlConstant> constants, ImmutableArray<string> strings)
    {
        var intType = new PrimitiveType(PrimitiveKind.I32);
        var voidType = new PrimitiveType(PrimitiveKind.Void);

        var fn = new HlFunction(new FunctionType([], 0), 5,
            ImmutableArray.Create<HlType>(types.Length > 0 ? types[0] : intType),
            [], [], []);

        return new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [], [], strings, [], types, [], [fn], globals, [], 5, constants);
    }

    [Fact]
    public void StringConstant_IsReadFromTheModulesConstantTable()
    {
        var stringType = new ObjectType("String", null, 0, [], [], [], false);
        var module = BuildModule(
            // Long enough for slot 7 to exist: a slot outside the global table is
            // not a global, and the emitter skips it rather than guessing.
            [0, 0, 0, 0, 0, 0, 0, 0], [stringType],
            [new HlConstant(7, [3, 0])],       // global 7 = Strings[3]
            ["", "", "", "Invalid constant value: "]);

        var map = InlinedGlobalsOf(module);

        Assert.Equal("\"Invalid constant value: \"", map[7]);
    }

    [Fact]
    public void ConstantTable_NotReadAsATypeForANonStringGlobal()
    {
        // The same table also carries collector bookkeeping, where the first index
        // is a *type*. Reading that as text would put a class name into a string
        // constant - a value that compiles and is nonsense.
        var other = new ObjectType("SomeClass", null, 0, [], [], [], false);
        var module = BuildModule([0, 0, 0, 0, 0, 0, 0, 0], [other],
            [new HlConstant(7, [3, 0])], ["", "", "", "not a string"]);

        Assert.DoesNotContain(7, InlinedGlobalsOf(module).Keys);
    }

    [Fact]
    public void CompanionGlobal_PrintsAsTheClass()
    {
        // The root-package companion of `Data` is `$Data`; the marker sits on the
        // short segment only.
        var companion = new ObjectType("$Data", null, 0, [], [], [], false);
        var module = BuildModule([0], [companion], [], []);

        Assert.Equal("Data", InlinedGlobalsOf(module)[0]);
    }

    [Fact]
    public void NestedCompanionGlobal_PrintsAsTheQualifiedClass()
    {
        // `h3d.$Engine` is the companion of `h3d.Engine`. Only the short segment
        // carries the marker, so the package is already the class's own - rejecting
        // names containing a `$` left 78 engine and timer reads unrendered.
        var companion = new ObjectType("h3d.$Engine", null, 0, [], [], [], false);
        var module = BuildModule([0], [companion], [], []);

        Assert.Equal("h3d.Engine", InlinedGlobalsOf(module)[0]);
    }

    [Fact]
    public void AStoredGlobal_IsNeverSubstituted()
    {
        // A global the game's own code writes holds a real value. Inlining an
        // expression over it would quietly change behaviour, so the store has to
        // disqualify the slot.
        var companion = new ObjectType("Data", null, 0, [], [], [], false);
        var intType = new PrimitiveType(PrimitiveKind.I32);
        var voidType = new PrimitiveType(PrimitiveKind.Void);

        var ins = new HlInstruction(HlOpcode.SetGlobal, ImmutableArray.Create(0, 1), 0);
        var fn = new HlFunction(new FunctionType([], 2), 5,
            ImmutableArray.Create<HlType>(companion, intType), [ins], [], []);

        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None),
            [], [], [], [], [companion, intType, voidType], [], [fn], [0], [], 5, []);

        Assert.DoesNotContain(0, InlinedGlobalsOf(module).Keys);
    }

    /// <summary>The emitter's own map, so the test exercises the shipped decision.</summary>
    private static System.Collections.Generic.IReadOnlyDictionary<int, string>
        InlinedGlobalsOf(HlModule module) =>
        ModuleEmitter.InlinedGlobalsFor(module);
}