namespace HLX.Core;

public sealed record HlDebugInfo(int FileIndex, int Line);

// One entry of a function's debug `assigns` table: the string-pool index of a
// local's name, paired with the position it was assigned at. A positive
// Position is the index of the writing instruction plus one, so the instruction
// that defines the variable is Instructions[Position - 1]; anything <= 0 means
// there is no assignment site (parameters, or locals the optimizer eliminated).
// Reconstructing variable names from this table is what turns a register dump
// into readable source.
//
// Assigned is the extra field HashLink 2.0 (bytecode v6) added. Its meaning
// isn't interpreted here; it is carried through so a writer can reproduce it.
public sealed record HlAssign(int NameIndex, int Position, int Assigned = 0);

public sealed record HlNative(
    string Lib,
    string Name,
    FunctionType Type,
    int FunctionIndex
);

public sealed record HlFunction(
    FunctionType Type,
    int FunctionIndex,
    ImmutableArray<HlType> Registers,
    ImmutableArray<HlInstruction> Instructions,
    ImmutableArray<HlDebugInfo> DebugInfo,    // empty when HasDebugInfo is not set
    ImmutableArray<HlAssign> Assigns          // empty when HasDebugInfo is not set
) : IEquatable<HlFunction>
{
    // Bytecode v7 stores a local name per function as a 1-based string-pool index
    // (0 = none), exposed by HashLink's hl_function_lname for non-method functions.
    // Decoded to a 0-based index, -1 when absent and always -1 before v7.
    public int LocalNameIndex { get; init; } = -1;

    // Registers is an ImmutableArray, so the generated equality would compare the
    // backing array's reference rather than the signature.
    public bool Equals(HlFunction? other) =>
        other is not null
        && FunctionIndex == other.FunctionIndex
        && Type.Equals(other.Type)
        && HlEquality.SeqEqual(Registers, other.Registers);

    public override int GetHashCode() =>
        HashCode.Combine(FunctionIndex, Type, HlEquality.SeqHash(Registers));
}
