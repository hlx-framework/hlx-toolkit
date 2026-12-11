namespace HLX.Core;

// One entry of the module's constants table (bytecode v4+): a global slot plus
// the types of the values reachable from it, so the collector knows what that
// slot roots. Purely bookkeeping - nothing executes it - but the writer needs it
// to reproduce the file.
public sealed record HlConstant(int GlobalIndex, ImmutableArray<int> FieldTypes)
{
    // FieldTypes is an ImmutableArray, so the generated equality would compare the
    // backing array's reference rather than the contents.
    public bool Equals(HlConstant? other) =>
        other is not null
        && GlobalIndex == other.GlobalIndex
        && HlEquality.SeqEqual(FieldTypes, other.FieldTypes);

    public override int GetHashCode() => HashCode.Combine(GlobalIndex, HlEquality.SeqHash(FieldTypes));
}

public sealed record HlModule(
    HlHeader Header,
    ImmutableArray<int> Ints,
    ImmutableArray<double> Floats,
    ImmutableArray<string> Strings,
    ImmutableArray<byte[]> Bytes,        // populated only when v5+ bytes pool is present
    ImmutableArray<HlType> Types,
    ImmutableArray<HlNative> Natives,
    ImmutableArray<HlFunction> Functions,
    ImmutableArray<int> Globals,         // type indices for each global slot
    ImmutableArray<string> DebugFiles,   // source file table (empty when no debug info)
    int EntryPoint,                      // index into Functions
    ImmutableArray<HlConstant> Constants // empty on bytecode before v4
);