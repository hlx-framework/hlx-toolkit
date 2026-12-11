namespace HLX.Core;

/// <summary>
/// Structural equality helpers for the model records.
/// </summary>
/// <remarks>
/// <see cref="ImmutableArray{T}"/>'s own <c>Equals</c> compares the underlying array
/// <em>reference</em>. A record's generated equality calls
/// <see cref="EqualityComparer{T}.Default"/> for each of its members, so any record
/// holding one of these arrays compares by reference - two separately-read copies of
/// the same type are "different", while two structurally identical entries in one
/// module are also "different". That breaks <c>Contains</c>, <c>Distinct</c> and
/// dictionary keys in ways that are silent rather than loud, so the affected records
/// override their equality through these helpers.
/// </remarks>
internal static class HlEquality
{
    public static bool SeqEqual<T>(ImmutableArray<T> a, ImmutableArray<T> b)
    {
        if (a.Length != b.Length) return false;

        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < a.Length; i++)
            if (!comparer.Equals(a[i], b[i])) return false;

        return true;
    }

    public static bool FieldEqual(HlField a, HlField b) => a.Name == b.Name && a.TypeIndex == b.TypeIndex;

    public static bool ProtoEqual(HlProto a, HlProto b) =>
        a.Name == b.Name && a.FunctionIndex == b.FunctionIndex && a.PrototypeIndex == b.PrototypeIndex;

    public static bool BindingEqual(HlBinding a, HlBinding b) =>
        a.FieldIndex == b.FieldIndex && a.FunctionIndex == b.FunctionIndex;

    public static bool FieldsEqual(ImmutableArray<HlField> a, ImmutableArray<HlField> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!FieldEqual(a[i], b[i])) return false;
        return true;
    }

    public static bool ProtosEqual(ImmutableArray<HlProto> a, ImmutableArray<HlProto> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!ProtoEqual(a[i], b[i])) return false;
        return true;
    }

    public static bool BindingsEqual(ImmutableArray<HlBinding> a, ImmutableArray<HlBinding> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!BindingEqual(a[i], b[i])) return false;
        return true;
    }

    public static bool ConstructsEqual(ImmutableArray<HlEnumConstruct> a, ImmutableArray<HlEnumConstruct> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            HlEnumConstruct x = a[i];
            HlEnumConstruct y = b[i];
            if (x.Name != y.Name
                || !SeqEqual(x.ParamTypes, y.ParamTypes)
                || !SeqEqual(x.ParamNames, y.ParamNames)) return false;
        }
        return true;
    }

    public static int SeqHash<T>(ImmutableArray<T> a)
    {
        var hash = new HashCode();
        hash.Add(a.Length);
        foreach (T item in a) hash.Add(item);
        return hash.ToHashCode();
    }
}