namespace HLX.Core;

// Fixed operand count per opcode, in HlOpcode order; -1 means the instruction
// carries a variable-length tail (a call argument list or a switch table).
// Shared by the reader and the writer so the two can never disagree about how
// an instruction is encoded.
internal static class HlOpcodeLayout
{
    private static readonly int[] Arity =
    [
        2, 2, 2, 2, 2, 2, 1, 3, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
        2, 2, 1, 1, 2, 3, 4, 5, 6, -1,
        -1, -1, -1, 2, 3, 3, 2, 2, 3, 3,
        2, 2, 3, 3, 2, 2, 2, 2, 3, 3,
        3, 3, 3, 3, 3, 3, 3, 3, 1, 2,
        2, 2, 2, 2, 2, 2, 0, 1, 1, 1,
        -1, 1, 2, 1, 3, 3, 3, 3, 3, 3,
        3, 3, 1, 2, 2, 2, 2, 2, 2, 2,
        -1, 2, 2, 4, 3, 0, 2, 3, 0, 3,
        3, 1,
    ];

    public static int OperandCount(HlOpcode op)
    {
        int i = (int)op;
        if ((uint)i >= (uint)Arity.Length)
            throw new InvalidDataException($"Unknown opcode 0x{i:X2}.");
        return Arity[i];
    }

    public static bool HasVariableTail(HlOpcode op) => OperandCount(op) < 0;
}