namespace HLX.Core;

[Flags]
public enum HlFeatureFlags
{
    None        = 0,
    HasDebugInfo = 1 << 0,
}

public sealed record HlHeader(int Version, HlFeatureFlags Flags)
{
    // Raw flag bits as they appeared on the wire. Only HasDebugInfo is defined
    // by the format; keeping the original value lets a writer reproduce flags
    // it has no name for.
    public int RawFlags { get; init; }

    // Bytecode v7 puts the total file size and a 16-byte build id right after the
    // version byte. FileSize is informational - a writer computes the real size -
    // and BuildId is empty for modules before v7.
    public int FileSize { get; init; }
    public ImmutableArray<byte> BuildId { get; init; } = ImmutableArray<byte>.Empty;

    // BuildId is an ImmutableArray, so the generated equality would compare the
    // backing array's reference rather than its contents.
    public bool Equals(HlHeader? other) =>
        other is not null
        && Version == other.Version
        && Flags == other.Flags
        && RawFlags == other.RawFlags
        && FileSize == other.FileSize
        && HlEquality.SeqEqual(BuildId, other.BuildId);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Version);
        hash.Add(Flags);
        hash.Add(RawFlags);
        hash.Add(FileSize);
        hash.Add(HlEquality.SeqHash(BuildId));
        return hash.ToHashCode();
    }
}
