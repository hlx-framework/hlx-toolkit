namespace HLX.Core;

// Jump operands are relative to Offset; Analysis resolves them to target indices.
public sealed record HlInstruction(
    HlOpcode Opcode,
    ImmutableArray<int> Operands,
    int Offset
)
{
    // Operands is an ImmutableArray, so the generated equality would compare the
    // backing array's reference rather than the instruction.
    public bool Equals(HlInstruction? other) =>
        other is not null
        && Opcode == other.Opcode
        && Offset == other.Offset
        && HlEquality.SeqEqual(Operands, other.Operands);

    public override int GetHashCode() =>
        HashCode.Combine(Opcode, Offset, HlEquality.SeqHash(Operands));
}
