namespace HLX.Analysis;

/// <summary>
/// Def/use facts about one function's instruction stream.
/// </summary>
/// <remarks>
/// HashLink emits straight-line code over a register file with no temporaries marked
/// as such, so recovering expressions means answering two questions per instruction:
/// which register does it write, and which does it read. The counts that follow -
/// how often a register is read, and whether a definition can be moved forward into
/// its single use - are what separate a real expression tree from a rename of the
/// same three-address code.
/// </remarks>
public sealed class DefUse
{
    /// Instruction count; Defined/Used index by instruction offset.
    public int InstructionCount => _defined.Length;

    private readonly ImmutableArray<int> _defined;
    private readonly ImmutableArray<ImmutableArray<int>> _used;
    private readonly ImmutableArray<int> _useCounts;
    private readonly ImmutableArray<int> _singleUseOf;   // instruction index, or -1

    private DefUse(
        ImmutableArray<int> defined,
        ImmutableArray<ImmutableArray<int>> used,
        ImmutableArray<int> useCounts,
        ImmutableArray<int> singleUseOf)
    {
        _defined = defined;
        _used = used;
        _useCounts = useCounts;
        _singleUseOf = singleUseOf;
    }

    public static DefUse Build(HlFunction function)
    {
        var instructions = function.Instructions;
        int count = instructions.Length;

        var defined = new int[count];
        var used = new ImmutableArray<int>[count];

        for (int i = 0; i < count; i++)
        {
            HlInstruction instr = instructions[i];
            defined[i] = HlOpcodeInfo.DefinesOperand0(instr.Opcode) && instr.Operands.Length > 0
                ? instr.Operands[0]
                : -1;

            var reads = new List<int>(4);
            foreach (int reg in RegisterOperands(instr))
            {
                // A definition's own destination is not a read.
                if (reg != defined[i]) reads.Add(reg);
            }
            used[i] = [.. reads];
        }

        int registerCount = function.Registers.Length;
        var useCounts = new int[Math.Max(0, registerCount)];
        var firstUse = new int[Math.Max(0, registerCount)];
        var secondUse = new int[Math.Max(0, registerCount)];

        for (int i = 0; i < registerCount; i++)
        {
            firstUse[i] = -1;
            secondUse[i] = -1;
        }

        for (int i = 0; i < count; i++)
        {
            foreach (int reg in used[i])
            {
                if ((uint)reg >= (uint)registerCount) continue;
                useCounts[reg]++;
                if (firstUse[reg] < 0) firstUse[reg] = i;
                else if (secondUse[reg] < 0) secondUse[reg] = i;
            }
        }

        // The one instruction that reads a register, or -1 if it is read more than once.
        var singleUseOf = new int[Math.Max(0, registerCount)];
        for (int reg = 0; reg < registerCount; reg++)
            singleUseOf[reg] = useCounts[reg] == 1 ? firstUse[reg] : -1;

        return new DefUse([.. defined], [.. used], [.. useCounts], [.. singleUseOf]);
    }

    /// <summary>Register written by instruction <paramref name="index"/>, or -1.</summary>
    public int Defined(int index) => (uint)index < (uint)_defined.Length ? _defined[index] : -1;

    /// <summary>Registers read by instruction <paramref name="index"/>.</summary>
    public ImmutableArray<int> Used(int index) => _used[index];

    /// <summary>How many times <paramref name="register"/> is read across the function.</summary>
    public int UseCount(int register) =>
        (uint)register < (uint)_useCounts.Length ? _useCounts[register] : 0;

    /// <summary>
    /// The single instruction reading <paramref name="register"/>, or -1 when it is
    /// read zero or more than one times.
    /// </summary>
    public int SingleUseOf(int register) =>
        (uint)register < (uint)_singleUseOf.Length ? _singleUseOf[register] : -1;

    /// <summary>
    /// Every register-typed operand, including the destination. Handles the
    /// variable-arity call forms, whose argument list follows a raw count.
    /// </summary>
    public static IEnumerable<int> RegisterOperands(HlInstruction instr)
    {
        ImmutableArray<HlOperandKind> kinds = HlOpcodeInfo.Operands(instr.Opcode);

        for (int k = 0; k < kinds.Length; k++)
        {
            if (kinds[k] != HlOperandKind.Register) continue;
            if (k < instr.Operands.Length) yield return instr.Operands[k];
        }

        // Call arguments: [dst, target, argCount, args...] for the call forms and
        // MakeEnum; [src, ...] for Switch, which reads its scrutinee.
        if (instr.Opcode is HlOpcode.CallN or HlOpcode.CallMethod
            or HlOpcode.CallThis or HlOpcode.CallClosure or HlOpcode.MakeEnum)
        {
            for (int k = 3; k < instr.Operands.Length; k++) yield return instr.Operands[k];
        }
    }

    /// <summary>
    /// True when evaluating the instruction cannot be observed out of order - no
    /// calls, no stores, no throws. Only these may be hoisted forward into a later
    /// instruction's operand.
    /// </summary>
    public static bool IsSideEffectFree(HlOpcode op) => op switch
    {
        HlOpcode.SetGlobal or HlOpcode.SetField or HlOpcode.SetThis or HlOpcode.DynSet
            or HlOpcode.SetI8 or HlOpcode.SetI16 or HlOpcode.SetMem or HlOpcode.SetArray
            or HlOpcode.Setref or HlOpcode.SetEnumField
            or HlOpcode.Throw or HlOpcode.Rethrow or HlOpcode.Trap
            or HlOpcode.Assert or HlOpcode.Prefetch or HlOpcode.Asm
            => false,

        >= HlOpcode.Call0 and <= HlOpcode.CallClosure => false,

        _ => true,
    };

    /// <summary>
    /// True when the definition at <paramref name="defIndex"/> may be inlined at its
    /// single use <paramref name="useIndex"/>, given the function's instruction list.
    /// </summary>
    public bool CanInlineInto(HlFunction function, int defIndex, int useIndex)
    {
        if (defIndex < 0 || useIndex <= defIndex || useIndex >= function.Instructions.Length)
            return false;

        // Deliberately no purity check on the definition itself. What matters is
        // what sits *between* it and its use, and the loop below enforces exactly
        // that. Requiring the definition to be pure as well would rule out every
        // call result - by far the most common value-producing instruction - and buy
        // nothing, since nothing that could observe the call may intervene.
        int dst = Defined(defIndex);
        if (dst < 0) return false;

        for (int i = defIndex + 1; i < useIndex; i++)
        {
            HlInstruction between = function.Instructions[i];

            // The destination must still hold this value at the use site.
            if (Defined(i) == dst) return false;
            if (!IsSideEffectFree(between.Opcode)) return false;
        }

        return true;
    }
}