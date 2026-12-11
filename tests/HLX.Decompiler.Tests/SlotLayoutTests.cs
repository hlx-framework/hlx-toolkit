using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Decompiler.Tests;

/// <summary>
/// Slot layout across an inheritance chain.
/// <para>
/// HashLink flattens fields and protos base-first: every slot a superclass
/// declares sits below every slot its subclass declares. Both lookups here
/// originally searched from the derived type downward, which finds the wrong
/// entry for every inherited slot - and in a deep hierarchy most slots are
/// inherited, so this degraded silently into bare <c>field[N]</c> /
/// <c>proto[N]</c> indices across the whole emitted tree.
/// </para>
/// </summary>
public class SlotLayoutTests
{
    private static HlType I32 => new PrimitiveType(PrimitiveKind.I32);

    /// <summary>
    /// base(2 fields, 2 protos) <- mid(1 field, 1 proto) <- leaf(1 field, 1 proto).
    /// Flattened: base holds 0-1, mid holds 2, leaf holds 3.
    /// </summary>
    private static HlModule Hierarchy()
    {
        // Type indices: 0=I32, 1=Base, 2=Mid, 3=Leaf. So Base has no super,
        // Mid's super is 1, and Leaf's is 2.
        HlType baseT = new ObjectType("pkg.Base", null, 0,
            [new HlField("b0", 0), new HlField("b1", 0)],
            [new HlProto("bm", 0, -1), new HlProto("bn", 1, -1)], []);

        HlType midT = new ObjectType("pkg.Mid", 1, 0,
            [new HlField("m0", 0)],
            [new HlProto("mm", 2, -1)], []);

        HlType leafT = new ObjectType("pkg.Leaf", 2, 0,
            [new HlField("l0", 0)],
            [new HlProto("lm", 3, -1)], []);

        return new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [I32, baseT, midT, leafT], [], [], [], [], 0, []);
    }

    /// <summary>Reads a field of register 0 with GetThis at the given slot.</summary>
    private static string FieldOf(HlModule module, int slot) => Render(module, HlOpcode.GetThis, [0, slot]);

    private static string ProtoOf(HlModule module, int slot) => Render(module, HlOpcode.CallThis, [9, slot, 0]);

    private static string Render(HlModule module, HlOpcode op, int[] ops)
    {
        // Register 0 is the receiver; the rest are Ints.
        var registers = ImmutableArray.CreateBuilder<HlType>(10);
        registers.Add(module.Types[3]);              // r0 = Leaf
        for (int i = 1; i < 10; i++) registers.Add(I32);

        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(),
            [new HlInstruction(op, [.. ops], 0)], [], []);

        var lowering = new IrLowering(fn, module, new Dictionary<int, string>());
        IrStatement? stmt = lowering.Lower(fn.Instructions[0]);
        return HaxePrinter.Print(new AstBlock(stmt is null ? [] : [new AstLeaf(stmt)]))[0].Text;
    }

    [Theory]
    [InlineData(0, "b0")]
    [InlineData(1, "b1")]
    [InlineData(2, "m0")]
    [InlineData(3, "l0")]
    public void FieldSlots_ResolveBaseFirst(int slot, string expected) =>
        Assert.Equal($"r0 = this.{expected};", FieldOf(Hierarchy(), slot));

    [Theory]
    [InlineData(0, "bm")]
    [InlineData(1, "bn")]
    [InlineData(2, "mm")]
    [InlineData(3, "lm")]
    public void ProtoSlots_ResolveBaseFirst(int slot, string expected) =>
        Assert.Contains(expected, ProtoOf(Hierarchy(), slot), StringComparison.Ordinal);

    [Fact]
    public void SlotPastTheWholeChain_StaysUnresolved() =>
        Assert.Equal("r0 = this.field[9];", FieldOf(Hierarchy(), 9));
}