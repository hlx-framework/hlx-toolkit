using System.Collections.Immutable;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Stdlib idiom recognition: Haxe lowers `a + b` on strings to a call to
/// String::__add__, and stringifying a number to std.itos(x, new Ref(x)). Both are
/// the most common calls in a real module, so both are printed as the operator the
/// programmer actually wrote.
/// </summary>
public class IdiomsTests
{
    // Findexes are assigned by the compiler and differ per build, so the tests
    // resolve the same names the decompiler matches on.
    private const int StringAdd = 21;
    private const int StdItoS = 22;

    private static ImmutableArray<string> Names { get; } =
    [
        "String::__add__", "std.itos", "std.someOtherCall",
    ];

    private static IReadOnlyList<string> Lower(ImmutableArray<HlInstruction> instructions)
    {
        var registers = ImmutableArray.CreateBuilder<HlType>(6);
        for (int i = 0; i < 6; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));

        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(), instructions, [], []);
        var module = new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [1, 2], [0], ["x"], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void)],
            [], [fn], [0, 0, 0, 0, 0, 0, 0, 0, 0], [], 0, []);

        var names = new Dictionary<int, string>
        {
            [StringAdd] = "String::__add__",
            [StdItoS] = "std.itos",
        };

        var lowering = new IrLowering(fn, module, names);
        return lowering.LowerSequence(instructions, DefUse.Build(fn))
            .Select(s => HaxePrinter.Print(new AstBlock([new AstLeaf(s)]))[0].Text)
            .ToList();
    }

    private static ImmutableArray<HlInstruction> Ops(params HlInstruction[] ops)
    {
        var result = ImmutableArray.CreateBuilder<HlInstruction>(ops.Length);
        for (int i = 0; i < ops.Length; i++) result.Add(ops[i] with { Offset = i });
        return result.ToImmutable();
    }

    private static HlInstruction At(HlOpcode op, params int[] operands) => new(op, [.. operands], 0);

    [Fact]
    public void StringAdd_BecomesTheConcatenationOperator()
    {
        // Each value is read exactly once, so the whole chain folds into the return.
        var lines = Lower(Ops(
            At(HlOpcode.GetGlobal, 0, 7),
            At(HlOpcode.GetGlobal, 1, 8),
            At(HlOpcode.Call2, 2, StringAdd, 0, 1),
            At(HlOpcode.Ret, 2)));

        // The call folds into the return as well, so the whole chain is one line.
        Assert.Equal(["return g7 + g8;"], lines);
        Assert.DoesNotContain(lines, l => l.Contains("__add__"));
    }

    [Fact]
    public void ItoS_BecomesStdString()
    {
        // r0 is read twice (once for the value, once inside the Ref), so it stays a
        // register - but the Ref and the call still collapse to one Std.string.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 0, 0),
            At(HlOpcode.Ref, 1, 0),
            At(HlOpcode.Call2, 2, StdItoS, 0, 1),
            At(HlOpcode.Ret, 2)));

        Assert.Contains(lines, l => l.Contains("Std.string("));
        Assert.DoesNotContain(lines, l => l.Contains("std.itos"));
        Assert.DoesNotContain(lines, l => l.Contains("Ref("));
    }

    [Fact]
    public void UnknownCallee_IsLeftAsAnOrdinaryCall()
    {
        var lines = Lower(Ops(
            At(HlOpcode.Int, 0, 0),
            At(HlOpcode.Int, 1, 1),
            At(HlOpcode.Call2, 0, 99, 0, 1),
            At(HlOpcode.Ret, 0)));

        Assert.Contains(lines, l => l.Contains("fn#99(r0, 2);"));
    }

    [Fact]
    public void IdiomMatchesByNameNotByFindex()
    {
        // The same findex carrying a different name must not be rewritten - that is
        // the guard against an index-based match, which would silently corrupt any
        // module compiled by a different Haxe version.
        var registers = ImmutableArray.CreateBuilder<HlType>(4);
        for (int i = 0; i < 4; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));
        var instructions = Ops(
            At(HlOpcode.Int, 0, 0),
            At(HlOpcode.Int, 1, 1),
            At(HlOpcode.Call2, 0, StringAdd, 0, 1),
            At(HlOpcode.Ret, 0));
        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(), instructions, [], []);
        var module = new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [1, 2], [0], ["x"], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void)],
            [], [fn], [0, 0, 0, 0, 0, 0, 0, 0, 0], [], 0, []);

        // StringAdd now means something else entirely.
        var lowering = new IrLowering(fn, module,
            new Dictionary<int, string> { [StringAdd] = "some.UserDefined::add" });
        var lines = lowering.LowerSequence(instructions, DefUse.Build(fn))
            .Select(s => HaxePrinter.Print(new AstBlock([new AstLeaf(s)]))[0].Text)
            .ToList();

        Assert.Contains(lines, l => l.Contains("some.UserDefined::add"));
        Assert.DoesNotContain(lines, l => l.Contains("1 + 2"));
    }
}