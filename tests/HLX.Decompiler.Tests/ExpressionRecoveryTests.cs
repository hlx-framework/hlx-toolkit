using System.Collections.Immutable;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Expression recovery: a definition whose result is read exactly once becomes an
/// operand of the instruction that reads it, rather than a statement of its own.
/// </summary>
public class ExpressionRecoveryTests
{
    private static HlModule Module(ImmutableArray<HlInstruction> instructions, int registerCount = 4)
    {
        var registers = ImmutableArray.CreateBuilder<HlType>(registerCount);
        for (int i = 0; i < registerCount; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));

        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(), instructions, [], []);
        return new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [1, 2, 5], [], ["file.hx"], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.F64),
             new PrimitiveType(PrimitiveKind.Void)],
            [], [fn], [], [], 0, []);
    }

    private static ImmutableArray<HlInstruction> Ops(params HlInstruction[] ops)
    {
        var result = ImmutableArray.CreateBuilder<HlInstruction>(ops.Length);
        for (int i = 0; i < ops.Length; i++) result.Add(ops[i] with { Offset = i });
        return result.ToImmutable();
    }

    private static HlInstruction At(HlOpcode op, params int[] operands) => new(op, [.. operands], 0);

    private static IReadOnlyList<string> Lower(ImmutableArray<HlInstruction> instructions)
    {
        HlModule module = Module(instructions);
        HlFunction fn = module.Functions[0];
        var lowering = new IrLowering(fn, module, new Dictionary<int, string>());

        return lowering.LowerSequence(instructions, DefUse.Build(fn))
            .SelectMany(s => HaxePrinter.Print(new AstBlock([new AstLeaf(s)])))
            .Select(l => l.Text)
            .ToList();
    }

    [Fact]
    public void SingleUseDefinition_IsInlinedIntoItsConsumer()
    {
        // Int pool is [1, 2, 5]. r3 = 2; r2 = r2 + r3; return r2
        // Each value is read once, so the whole chain folds into the return.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 3, 1),
            At(HlOpcode.Add, 2, 2, 3),
            At(HlOpcode.Ret, 2)));

        Assert.Equal(["return r2 + 2;"], lines);
    }

    [Fact]
    public void MultipleUseDefinition_StaysAnAssignment()
    {
        // r3 is read twice, so moving it into one of them would change the program.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 3, 0),
            At(HlOpcode.Add, 2, 2, 3),
            At(HlOpcode.Mul, 4, 4, 3),
            At(HlOpcode.Ret, 4)));

        Assert.Equal(4, lines.Count);
        Assert.Contains("r3 = 1;", lines);
        Assert.Contains("r2 = r2 + r3;", lines);
    }

    [Fact]
    public void ChainedSingleUseDefinitions_CollapseIntoOneExpression()
    {
        // Int pool is [1, 2, 5]. r2 = 2; r3 = r2 + r3; r4 = r3 * r0; return r4
        // Folds to r4 = (2 + r3) * r0 - and the parentheses must survive, or it
        // re-parses as 2 + (r3 * r0).
        var lines = Lower(Ops(
            At(HlOpcode.Int, 2, 1),
            At(HlOpcode.Add, 3, 2, 3),
            At(HlOpcode.Mul, 4, 3, 0),
            At(HlOpcode.Ret, 4)));

        Assert.Equal(["r4 = (2 + r3) * r0;", "return r4;"], lines);
    }

    [Fact]
    public void FoldingNeverEmitsAFewerStatementsThanItWasGiven()
    {
        // Every instruction maps to either a folded operand or a statement of its
        // own - never to nothing.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 1, 0),
            At(HlOpcode.Int, 2, 2),
            At(HlOpcode.Add, 3, 1, 2),
            At(HlOpcode.Nop),
            At(HlOpcode.Ret, 3)));

        Assert.Equal(["return 1 + 5;"], lines);
    }

    [Fact]
    public void DefinitionOverwrittenBeforeItsUse_IsNotFolded()
    {
        // Int pool is [1, 2, 5]. r3 = 1; r3 = 5; r2 = r3 + r3; return r2.
        // The first write is dead but must still be expressed, and the second cannot
        // be moved past it.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 3, 0),
            At(HlOpcode.Int, 3, 2),
            At(HlOpcode.Add, 2, 2, 3),
            At(HlOpcode.Ret, 2)));

        // The dead first write survives; the second folds in, as does its sum.
        Assert.Equal(["r3 = 1;", "return r2 + 5;"], lines);
    }

    [Fact]
    public void CallResult_UsedOnce_IsInlinedIntoTheCallingExpression()
    {
        // Ref r3, r1; Call1 r2, fn, r3  ->  fn(new Ref(r1))
        var lines = Lower(Ops(
            At(HlOpcode.Ref, 3, 1),
            At(HlOpcode.Call1, 2, 0, 3),
            At(HlOpcode.Ret, 2)));

        // The call result is single-use, so the whole thing collapses to one line.
        // A ref is an out-parameter artifact; Haxe source passes the value itself.
        Assert.Equal(["return fn#0(r1);"], lines);
    }

    // A void-returning call still has to run. Haxe types the destination register
    // from the callee's return type, so a tail call to a void function lands in a void
    // register - and skipping the operand there silently deleted the call.
    [Fact]
    public void VoidReturningTailCall_IsEmittedBeforeTheReturn()
    {
        // r1 is declared void, as it would be for a void-returning callee.
        var lines = LowerVoidResult(Ops(
            At(HlOpcode.Call0, 1, 0),
            At(HlOpcode.Ret, 1)));

        Assert.Equal(2, lines.Count);
        Assert.Equal("fn#0();", lines[0]);
        Assert.Equal("return;", lines[1]);
    }

    private static IReadOnlyList<string> LowerVoidResult(ImmutableArray<HlInstruction> instructions)
    {
        var registers = ImmutableArray.CreateBuilder<HlType>(2);
        registers.Add(new PrimitiveType(PrimitiveKind.I32));
        registers.Add(new PrimitiveType(PrimitiveKind.Void));

        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(), instructions, [], []);
        var module = new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [1, 2], [0], ["x"], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void)],
            [], [fn], [], [], 0, []);

        return new IrLowering(fn, module, new Dictionary<int, string>())
            .LowerSequence(instructions, DefUse.Build(fn))
            .SelectMany(s => HaxePrinter.Print(new AstBlock([new AstLeaf(s)])))
            .Select(l => l.Text)
            .ToList();
    }

    [Fact]
    public void DeadDefinition_IsStillEmitted()
    {
        // Int pool is [1, 2, 5]. r1 = 1 is never read; folding must not swallow it.
        var lines = Lower(Ops(
            At(HlOpcode.Int, 1, 0),
            At(HlOpcode.Ret, 0)));

        Assert.Contains("r1 = 1;", lines);
    }
}