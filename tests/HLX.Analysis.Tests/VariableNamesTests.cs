using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Analysis.Tests;

/// <summary>
/// Variable-name recovery from the debug assigns table.
///
/// Hand-built modules rather than the fixture: the shapes that matter here (register
/// reuse, the receiver offset for methods vs statics vs constructors) each need
/// specific register layouts that no single compiled function would produce.
/// </summary>
public class VariableNamesTests
{
    private const int I32 = 0;   // type-table index of i32
    private const int F64 = 1;   // type-table index of f64
    private const int VOID = 2;  // type-table index of void
    private const int KLASS = 3; // type-table index of Klass

    private static readonly ImmutableArray<string> Strings =
        ["Klass", "$Klass", "method", "p1", "p2", "local", "first", "second", "ctorArg"];

    private static readonly ImmutableArray<HlType> Types =
    [
        new PrimitiveType(PrimitiveKind.I32),
        new PrimitiveType(PrimitiveKind.F64),
        new PrimitiveType(PrimitiveKind.Void),
        new ObjectType("Klass", null, 0,
            ImmutableArray<HlField>.Empty,
            ImmutableArray.Create(new HlProto("method", FindexMethod, -1)),
            ImmutableArray<HlBinding>.Empty),
        // The companion carries the constructor as a field binding; the class itself
        // declares neither.
        new ObjectType("$Klass", null, 0,
            ImmutableArray<HlField>.Empty,
            ImmutableArray<HlProto>.Empty,
            ImmutableArray.Create(new HlBinding(1, FindexCtor))),
    ];

    private const int FindexCtor = 12;
    private const int FindexMethod = 11;
    private const int FindexStatic = 10;

    private static HlModule Module(params HlFunction[] functions) => new(
        new HlHeader(4, HlFeatureFlags.None) { RawFlags = 1 },
        [0], [0.0], Strings, [],
        Types, [], [.. functions], [],
        ["file.hx"], 0, []);

    private static HlFunction Function(
        int findex, ImmutableArray<int> argTypes, int returnType,
        ImmutableArray<HlType> registers, ImmutableArray<HlInstruction> instructions,
        ImmutableArray<HlAssign> assigns) =>
        new(new FunctionType(argTypes, returnType), findex, registers, instructions, [], assigns);

    private static ImmutableArray<HlInstruction> Ops(params HlInstruction[] ops) => [.. ops];

    private static HlInstruction At(HlOpcode op, int offset, params int[] operands) =>
        new(op, [.. operands], offset);

    // --- locals --------------------------------------------------------------

    [Fact]
    public void Local_AssignedByInstructionOffsetOneLessThanItsPosition()
    {
        // offset 1 writes r2, and the assigns entry says pos = 2.
        var fn = Function(FindexStatic, [I32, I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32),
             new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Int, 0, 0, 0),
                At(HlOpcode.Add, 1, 2, 0, 1),
                At(HlOpcode.Ret, 2, 2)),
            [new HlAssign(5, 2)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Equal("local", names.NameAt(2, 1));
    }

    [Fact]
    public void RegisterReuse_NamesFollowTheInstructionThatWroteThem()
    {
        // r2 is written at offset 1 and r1 at offset 2; each carries its own name,
        // so the same register file has to answer differently at each point.
        var fn = Function(FindexStatic, [I32, I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32),
             new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Int, 0, 1, 0),
                At(HlOpcode.Int, 1, 2, 0),
                At(HlOpcode.Int, 2, 1, 0),
                At(HlOpcode.Ret, 3, 1)),
            [new HlAssign(6, 2), new HlAssign(7, 3)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(2, 0));       // before r2 was written
        Assert.Equal("first", names.NameAt(2, 1));
        Assert.Equal("first", names.NameAt(2, 2));   // still the live variable
        Assert.Null(names.NameAt(1, 1));       // r1's name only starts at offset 2
        Assert.Equal("second", names.NameAt(1, 2));
    }

    [Fact]
    public void AssignPositionOfZeroOrLess_IsNotALocal()
    {
        // These mark parameters (or locals the optimizer removed), not assignments.
        var fn = Function(FindexStatic, [I32, I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(3, 0), new HlAssign(4, -1)]);

        var names = VariableNames.Build(fn, Module(fn));

        // They are not attached to any register as locals.
        Assert.Equal("p1", names.NameAt(0, 0));
        Assert.Equal("p2", names.NameAt(1, 0));
    }

    [Fact]
    public void EntryFromInstructionThatDoesNotDefineARegister_IsIgnored()
    {
        // Offset 1 is a jump, which defines nothing; the name must not land anywhere.
        var fn = Function(FindexStatic, [I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Int, 0, 0, 0),
                At(HlOpcode.JAlways, 1, 0),
                At(HlOpcode.Ret, 2, 0)),
            [new HlAssign(5, 2)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 1));
    }

    // --- parameters ----------------------------------------------------------

    [Fact]
    public void StaticFunction_ParametersStartAtRegisterZero()
    {
        var fn = Function(FindexStatic, [I32, I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(3, 0), new HlAssign(4, 0)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Equal("p1", names.NameAt(0, 0));
        Assert.Equal("p2", names.NameAt(1, 0));
    }

    [Fact]
    public void Method_ParametersSkipTheReceiverRegister()
    {
        var fn = Function(FindexMethod, [KLASS, I32], VOID,
            [Types[KLASS], new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(3, 0)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 0));      // `this` is never in the assigns table
        Assert.Equal("p1", names.NameAt(1, 0));
    }

    [Fact]
    public void Constructor_ParametersSkipTheReceiverRegister()
    {
        // The ctor is a binding on the $Klass companion and returns void.
        var fn = Function(FindexCtor, [KLASS, I32], VOID,
            [Types[KLASS], new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(8, 0)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 0));
        Assert.Equal("ctorArg", names.NameAt(1, 0));
    }

    [Fact]
    public void StaticFactory_ReturnsAValue_SoIsNotTreatedAsAConstructor()
    {
        // Same register shape as a method, but it returns Klass rather than void and
        // Klass does not declare it as a proto - so register 0 is a real argument.
        var fn = Function(FindexStatic, [KLASS], KLASS,
            [Types[KLASS]],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(3, 0)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Equal("p1", names.NameAt(0, 0));
    }

    [Fact]
    public void ParameterName_StopsAtFirstTypeMismatch_RatherThanShifting()
    {
        // The first parameter is an i32 but register 0 is Klass, so the positional
        // mapping cannot hold and nothing is guessed.
        var fn = Function(FindexStatic, [F64, I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)),
            [new HlAssign(3, 0), new HlAssign(4, 0)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 0));
        Assert.Null(names.NameAt(1, 0));
    }

    // --- absence of debug info ----------------------------------------------

    [Fact]
    public void NoAssigns_YieldsNoNames()
    {
        var fn = Function(FindexStatic, [I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Ret, 0, 0)), []);

        Assert.True(VariableNames.Build(fn, Module(fn)).IsEmpty);
    }

    [Fact]
    public void UnknownNameIndex_IsIgnored()
    {
        var fn = Function(FindexStatic, [I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Int, 0, 0, 0)),
            [new HlAssign(9999, 1)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 0));
    }

    [Fact]
    public void PositionPastEndOfCode_IsIgnored()
    {
        var fn = Function(FindexStatic, [I32], VOID,
            [new PrimitiveType(PrimitiveKind.I32)],
            Ops(At(HlOpcode.Int, 0, 0, 0)),
            [new HlAssign(5, 99)]);

        var names = VariableNames.Build(fn, Module(fn));

        Assert.Null(names.NameAt(0, 0));
    }
}