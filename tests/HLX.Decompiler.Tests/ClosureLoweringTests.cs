using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Closure construction.
/// <para>
/// All three closure opcodes name a method of a known type — the difference is
/// only where the receiver and the proto index sit. <c>InstanceClosure</c> was
/// reading its proto index as a findex and looking it up in the function table,
/// where it never resolves, so every instance closure came out as
/// <c>fn#N (File.hx:line)</c> and was emitted as <c>null</c>.
/// </para>
/// </summary>
public class ClosureLoweringTests
{
    // Types: 0=AsyncSocket 1=Handler. Handler declares `onMessage` at proto 0.
    private static HlModule Module() => new(
        new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
        [
            new ObjectType("pkg.AsyncSocket", null, 0, [], [], []),
            new ObjectType("pkg.Handler", null, 0, [], [new HlProto("onMessage", 0, -1)], []),
            new PrimitiveType(PrimitiveKind.Void),
        ],
        [], [], [], [], 0, []);

    /// <summary>r0 is the Handler receiver, r1/r2 are ordinary registers.</summary>
    private static string Render(
        HlOpcode op, int[] ops, Dictionary<int, string>? findexNames = null)
    {
        var registers = ImmutableArray.CreateBuilder<HlType>(4);
        registers.Add(Module().Types[1]);   // r0 = Handler
        for (int i = 1; i < 4; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));

        var instr = new HlInstruction(op, [.. ops], 0);
        var fn = new HlFunction(new FunctionType([], 2), 0, registers.ToImmutable(), [instr], [], []);
        var module = Module();

        var lowering = new IrLowering(fn, module, findexNames ?? new Dictionary<int, string>());
        IrStatement? stmt = lowering.Lower(instr);

        var printer = new HaxePrinter(new PrintOptions { HaxeSyntax = true, DeclareLocals = true });
        return printer.PrintTo(new AstBlock(stmt is null ? [] : [new AstLeaf(stmt)]))[0].Text;
    }

    [Fact]
    public void InstanceClosure_ResolvesTheProtoOnTheReceiver()
    {
        // dst=r1, protoIdx=0, obj=r0
        string line = Render(HlOpcode.InstanceClosure, [1, 0, 0]);

        Assert.Equal("var tmp1 = tmp0.onMessage;", line);
    }

    [Fact]
    public void VirtualClosure_ResolvesTheProtoOnTheReceiver()
    {
        // dst=r1, obj=r0, protoIdx=0
        string line = Render(HlOpcode.VirtualClosure, [1, 0, 0]);

        Assert.Equal("var tmp1 = tmp0.onMessage;", line);
    }

    [Fact]
    public void ProtoPastTheTable_FallsBackToTheFindexAndIsNamedForDeclaration()
    {
        // The proto table yields a bare `proto[N]`, so the lookup falls back to the
        // findex name. That name still identifies a real function, so it is named
        // like any other unnamed function and declared - not emitted as `null`.
        string line = Render(HlOpcode.InstanceClosure, [1, 9, 0],
            new Dictionary<int, string> { [9] = "fn#9 (Handler.hx:42)" });

        Assert.Equal("var tmp1 = closure_9;", line);
    }
}