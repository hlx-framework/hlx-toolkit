namespace HLX.Analysis;

/// <summary>
/// Local variable names recovered for one function from its debug
/// <c>assigns</c> table.
/// </summary>
/// <remarks>
/// <para>
/// HashLink reuses registers aggressively, so a register is not a variable: the same
/// register can hold several different locals over the life of a function. Each
/// <see cref="HlAssign"/> therefore pairs a name with the offset of the instruction
/// that writes it, and this index turns that into "the variable in register R as of
/// instruction K" - which is the only question a decompiler actually asks.
/// </para>
/// <para>
/// The table splits two ways. An entry with a positive
/// <see cref="HlAssign.Position"/> is a local assigned by the instruction at
/// <c>Position - 1</c>; an entry with a non-positive position has no assignment site
/// and is a parameter. Parameters carry no position but do carry a name, and they
/// appear in declaration order at the head of the table, which is why real parameter
/// names survive even though their registers are fixed by the function's type.
/// </para>
/// <para>
/// Absent debug info there are simply no names, and callers fall back to displaying
/// register numbers; nothing here requires the table to be present.
/// </para>
/// </remarks>
public sealed class VariableNames
{
    public static readonly VariableNames Empty = new([]);

    // Per register, the assignments into it in ascending offset order. A register's
    // entries never overlap: each one starts a new variable in that register.
    private readonly ImmutableArray<ImmutableArray<(int Offset, string Name)>> _byRegister;

    private VariableNames(ImmutableArray<ImmutableArray<(int Offset, string Name)>> byRegister)
        => _byRegister = byRegister;

    public bool IsEmpty => _byRegister.IsDefaultOrEmpty;

    public static VariableNames Build(HlFunction function, HlModule module)
    {
        if (function.Assigns.IsEmpty) return Empty;

        IReadOnlyList<string> strings = module.Strings;
        int registerCount = function.Registers.Length;
        if (registerCount == 0) return Empty;

        var collected = new List<(int Offset, string Name)>[registerCount];

        foreach (HlAssign assign in function.Assigns)
        {
            if ((uint)assign.NameIndex >= (uint)strings.Count) continue;
            string name = strings[assign.NameIndex];
            if (string.IsNullOrEmpty(name)) continue;

            // Non-positive position: a parameter, handled below.
            if (assign.Position <= 0) continue;

            int offset = assign.Position - 1;
            if ((uint)offset >= (uint)function.Instructions.Length) continue;

            HlInstruction instr = function.Instructions[offset];
            if (!HlOpcodeInfo.DefinesOperand0(instr.Opcode) || instr.Operands.IsEmpty) continue;

            int reg = instr.Operands[0];
            if ((uint)reg >= (uint)registerCount) continue;

            (collected[reg] ??= []).Add((offset, name));
        }

        AssignParameterNames(function, module, collected);

        var byRegister = ImmutableArray.CreateBuilder<ImmutableArray<(int, string)>>(registerCount);
        for (int i = 0; i < registerCount; i++)
        {
            List<(int Offset, string Name)>? list = collected[i];
            if (list is null)
            {
                byRegister.Add([]);
                continue;
            }

            // The table can list the same variable more than once (an optimizer that
            // rewrote `x += e` leaves several positions behind). Keep the first, so
            // the register's timeline stays strictly ascending.
            list.Sort((a, b) => a.Offset.CompareTo(b.Offset));

            var ordered = ImmutableArray.CreateBuilder<(int, string)>(list.Count);
            int last = -1;
            foreach (var entry in list)
            {
                if (entry.Offset <= last) continue;
                last = entry.Offset;
                ordered.Add(entry);
            }
            byRegister.Add(ordered.ToImmutable());
        }

        return new VariableNames(byRegister.MoveToImmutable());
    }

    /// <summary>
    /// Consumes the head of the table's position-less entries as parameter names.
    /// The mapping is positional - parameter k lives in a known register - so each
    /// candidate is type-checked against that register's declared argument type and
    /// the walk stops at the first mismatch, leaving the remaining parameters
    /// unnamed rather than mislabelled.
    /// </summary>
    /// <remarks>
    /// The function's type lists the receiver as argument 0 for a method, but the
    /// assigns table does not name it, so names start one register later when there
    /// is a receiver. That receiver cannot be taken from the type: the bytecode
    /// stores a method's own type as <c>fun</c> rather than <c>method</c> often
    /// enough that <see cref="FunctionType.IsMethod"/> is unreliable, so it is
    /// detected structurally instead.
    /// </remarks>
    private static void AssignParameterNames(
        HlFunction function, HlModule module, List<(int Offset, string Name)>[] collected)
    {
        FunctionType type = function.Type;
        if (type.ArgTypes.IsDefaultOrEmpty) return;
        if (function.Registers.IsEmpty) return;

        int first = HasReceiver(function, module) ? 1 : 0;
        int assigned = 0;

        foreach (HlAssign assign in function.Assigns)
        {
            if (assign.Position > 0) continue;
            if ((uint)assign.NameIndex >= (uint)module.Strings.Length) return;

            // ArgTypes and the register list line up one for one, receiver included.
            int slot = first + assigned;
            if ((uint)slot >= (uint)function.Registers.Length) return;
            if ((uint)slot >= (uint)type.ArgTypes.Length) return;

            int declared = type.ArgTypes[slot];
            if ((uint)declared >= (uint)module.Types.Length) return;
            if (!SameType(function.Registers[slot], module.Types[declared])) return;

            string name = module.Strings[assign.NameIndex];
            if (string.IsNullOrEmpty(name)) return;

            // A parameter is live from the function's entry, so it claims offset 0.
            // Guard against a local already claiming the same slot.
            List<(int Offset, string Name)>? existing = collected[slot];
            if (existing is null || existing[0].Offset > 0)
                collected[slot] = existing is null ? [(0, name)] : InsertFirst(existing, name);

            assigned++;
        }
    }

    /// <summary>
    /// True when register 0 is <c>this</c>. Resolved structurally because the type
    /// alone is ambiguous in both directions: the bytecode stores a method's own type
    /// as <c>fun</c> rather than <c>method</c>, and a static whose first argument
    /// happens to be the owning class has the same register shape as a method.
    /// </summary>
    /// <remarks>
    /// Two shapes count. A method is a proto of register 0's own type. A constructor
    /// is instead a binding on the class's <em>companion</em> object - a distinct
    /// type named <c>$Class</c> - so it is matched on returning void, which is what
    /// separates it from a static factory. The residual ambiguity is a
    /// <c>static function f(x:OwnClass):Void</c>, which reads as a method and costs
    /// one register's name; mislabelling is limited to a cosmetic offset because the
    /// type check in <see cref="AssignParameterNames"/> rejects a wrong mapping.
    /// </remarks>
    private static bool HasReceiver(HlFunction function, HlModule module)
    {
        if (function.Registers[0] is not ObjectType self) return false;
        if (function.Type.ArgTypes.IsDefaultOrEmpty) return false;
        if ((uint)function.Type.ArgTypes[0] >= (uint)module.Types.Length) return false;
        if (!SameType(self, module.Types[function.Type.ArgTypes[0]])) return false;

        bool returnsVoid =
            (uint)function.Type.ReturnType < (uint)module.Types.Length
            && module.Types[function.Type.ReturnType] is PrimitiveType { Kind: PrimitiveKind.Void };

        foreach (HlType candidate in module.Types)
        {
            if (candidate is not ObjectType owner) continue;

            if (SameType(self, owner)
                && owner.Protos.Any(p => p.FunctionIndex == function.FunctionIndex))
                return true;

            if (returnsVoid
                && owner.Bindings.Any(b => b.FunctionIndex == function.FunctionIndex))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Structural type identity. Reference equality is the common case - the reader
    /// hands out the same table entry a register was indexed from - but a compiler
    /// may emit two structurally equal types as separate entries, so fall back to
    /// comparing what identifies them.
    /// </summary>
    private static bool SameType(HlType a, HlType b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.GetType() != b.GetType()) return false;

        return a switch
        {
            PrimitiveType p => p.Kind == ((PrimitiveType)b).Kind,
            AbstractType x => x.Name == ((AbstractType)b).Name,
            ObjectType x => x.Name == ((ObjectType)b).Name,
            EnumType x => x.Name == ((EnumType)b).Name,
            ReferenceType x => x.Kind == ((ReferenceType)b).Kind
                && x.InnerTypeIndex == ((ReferenceType)b).InnerTypeIndex,
            FunctionType x => x.IsMethod == ((FunctionType)b).IsMethod
                && x.ReturnType == ((FunctionType)b).ReturnType,
            _ => false,
        };
    }

    private static List<(int Offset, string Name)> InsertFirst(
        List<(int Offset, string Name)> existing, string name)
    {
        var merged = new List<(int Offset, string Name)>(existing.Count + 1) { (0, name) };
        merged.AddRange(existing);
        return merged;
    }

    /// <summary>
    /// The name of the variable held in <paramref name="register"/> as of the
    /// instruction at <paramref name="offset"/>, or null when that register has no
    /// debug name there.
    /// </summary>
    public string? NameAt(int register, int offset)
    {
        if (_byRegister.IsDefaultOrEmpty) return null;
        if ((uint)register >= (uint)_byRegister.Length) return null;

        ImmutableArray<(int Offset, string Name)> entries = _byRegister[register];
        if (entries.IsEmpty) return null;

        // A read before the register's first definition has no name. Well-formed
        // bytecode should not contain one, but reporting null is the safe answer.
        int lo = 0, hi = entries.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (entries[mid].Offset <= offset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        return found < 0 ? null : entries[found].Name;
    }
}