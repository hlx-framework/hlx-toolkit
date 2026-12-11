namespace HLX.Core;

public enum PrimitiveKind
{
    Void   = 0,
    U8     = 1,
    U16    = 2,
    I32    = 3,
    I64    = 4,
    F32    = 5,
    F64    = 6,
    Bool   = 7,
    Bytes  = 8,
    Dyn    = 9,
    Array  = 12,
    Type   = 13,
    DynObj = 16,
    Guid   = 23,
}

// ref<T> (code 14), null<T> (code 19), packed<T> (code 22).
public enum ReferenceKind { Ref, Null, Packed }

public abstract record HlType;

public sealed record PrimitiveType(PrimitiveKind Kind) : HlType;

// Covers both `fun` (code 10) and `method` (code 20).
public sealed record FunctionType(
    ImmutableArray<int> ArgTypes,
    int ReturnType,
    bool IsMethod = false
) : HlType
{
    // ArgTypes is an ImmutableArray, so the generated equality would compare the
    // backing array's reference rather than the signature.
    public bool Equals(FunctionType? other) =>
        other is not null
        && ReturnType == other.ReturnType
        && IsMethod == other.IsMethod
        && HlEquality.SeqEqual(ArgTypes, other.ArgTypes);

    public override int GetHashCode() =>
        HashCode.Combine(ReturnType, IsMethod, HlEquality.SeqHash(ArgTypes));
}

// Covers both `obj` (code 11) and `struct` (code 21).
public sealed record ObjectType(
    string Name,
    int? SuperIndex,                    // null = no super
    int GlobalValue,                    // 0 = none
    ImmutableArray<HlField> Fields,
    ImmutableArray<HlProto> Protos,
    ImmutableArray<HlBinding> Bindings,
    bool IsStruct = false
) : HlType
{
    public bool Equals(ObjectType? other) =>
        other is not null
        && Name == other.Name
        && SuperIndex == other.SuperIndex
        && GlobalValue == other.GlobalValue
        && IsStruct == other.IsStruct
        && HlEquality.FieldsEqual(Fields, other.Fields)
        && HlEquality.ProtosEqual(Protos, other.Protos)
        && HlEquality.BindingsEqual(Bindings, other.Bindings);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(SuperIndex);
        hash.Add(GlobalValue);
        hash.Add(IsStruct);
        hash.Add(HlEquality.SeqHash(Fields));
        hash.Add(HlEquality.SeqHash(Protos));
        hash.Add(HlEquality.SeqHash(Bindings));
        return hash.ToHashCode();
    }
}

public sealed record VirtualType(ImmutableArray<HlField> Fields) : HlType
{
    public bool Equals(VirtualType? other) =>
        other is not null && HlEquality.FieldsEqual(Fields, other.Fields);

    public override int GetHashCode() => HlEquality.SeqHash(Fields);
}

public sealed record EnumType(
    string Name,
    int GlobalValue,
    ImmutableArray<HlEnumConstruct> Constructs
) : HlType
{
    public bool Equals(EnumType? other) =>
        other is not null
        && Name == other.Name
        && GlobalValue == other.GlobalValue
        && HlEquality.ConstructsEqual(Constructs, other.Constructs);

    public override int GetHashCode() =>
        HashCode.Combine(Name, GlobalValue, HlEquality.SeqHash(Constructs));
}

public sealed record AbstractType(string Name) : HlType;

public sealed record ReferenceType(ReferenceKind Kind, int InnerTypeIndex) : HlType;

public sealed record HlField(string Name, int TypeIndex);

// FunctionIndex is in the unified findex space; PrototypeIndex is the
// overridden slot in the parent's proto table, -1 if none.
public sealed record HlProto(string Name, int FunctionIndex, int PrototypeIndex);

public sealed record HlBinding(int FieldIndex, int FunctionIndex);

public sealed record HlEnumConstruct(string Name, ImmutableArray<int> ParamTypes)
{
    // Bytecode v7 stores a name for every constructor parameter as a 1-based
    // string-pool index (0 = unnamed). Decoded here to the 0-based index the rest
    // of the model uses, -1 for unnamed; empty before v7.
    public ImmutableArray<int> ParamNames { get; init; } = ImmutableArray<int>.Empty;

    // ParamTypes/ParamNames are ImmutableArrays, so the generated equality would
    // compare their backing arrays by reference.
    public bool Equals(HlEnumConstruct? other) =>
        other is not null
        && Name == other.Name
        && HlEquality.SeqEqual(ParamTypes, other.ParamTypes)
        && HlEquality.SeqEqual(ParamNames, other.ParamNames);

    public override int GetHashCode() =>
        HashCode.Combine(Name, HlEquality.SeqHash(ParamTypes), HlEquality.SeqHash(ParamNames));
}
