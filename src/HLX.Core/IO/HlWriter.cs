using System.Text;

namespace HLX.Core.IO;

/// <summary>
/// Serializes an <see cref="HlModule"/> back to the HashLink binary format.
/// </summary>
/// <remarks>
/// <para>
/// The writer is the inverse of <see cref="HlReader"/>. It serves two purposes:
/// it proves the reader is complete (any field the reader drops shows up
/// immediately as a byte mismatch), and it is the differential oracle the
/// decompiler needs - a round-tripped file can be compared against its original
/// without needing an <c>hl</c> VM anywhere in the loop.
/// </para>
/// <para>
/// Index and pool encodings are canonical: shortest-form variable-length
/// integers, one trailing NUL per string. HashLink's own writer emits the same
/// canonical forms, which is what lets the round trip be byte-for-byte.
/// </para>
/// </remarks>
public static class HlWriter
{
    public static void Write(Stream stream, HlModule module)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(module);
        new HlBinaryWriter(stream).WriteModule(module);
    }

    /// <summary>Serializes a module to a byte array.</summary>
    public static byte[] ToBytes(HlModule module)
    {
        using var ms = new MemoryStream();
        Write(ms, module);
        return ms.ToArray();
    }
}

internal sealed class HlBinaryWriter(Stream stream)
{
    private readonly Dictionary<string, int> _stringIndex = new(StringComparer.Ordinal);

    // Reference identity, deliberately: the module's type table may contain two
    // structurally identical entries, and a register referencing the second one must
    // be written back as the second index. Structural equality would fold them.
    private readonly Dictionary<HlType, int> _typeIndex = new(ReferenceEqualityComparer.Instance);

    // Scratch buffer for UTF-8 payload chunks, grown on demand.
    private byte[] _scratch = new byte[256];

    internal void WriteModule(HlModule m)
    {
        int version = m.Header.Version;
        IndexPools(m);

        if (version >= 7)
        {
            // The v7 header carries the total file size, which is only known once the
            // body has been serialized. Write the body to a buffer first, then prepend
            // the real header with the computed size.
            using var body = new MemoryStream();
            var bodyWriter = new HlBinaryWriter(body);
            bodyWriter.IndexPools(m);
            bodyWriter.WriteBody(m, version);

            stream.Write("HLB"u8);
            WriteByte((byte)version);
            WriteI32(4 + 4 + 16 + (int)body.Length);
            WriteBuildId(m.Header.BuildId);
            body.Position = 0;
            body.CopyTo(stream);
            return;
        }

        stream.Write("HLB"u8);
        WriteByte((byte)version);
        WriteBody(m, version);
    }

    private void IndexPools(HlModule m)
    {
        for (int i = 0; i < m.Strings.Length; i++) _stringIndex.TryAdd(m.Strings[i], i);
        for (int i = 0; i < m.Types.Length; i++) _typeIndex.TryAdd(m.Types[i], i);
    }

    // Everything after the magic/version byte(s) - the part whose length the v7
    // header's file_size field counts.
    private void WriteBody(HlModule m, int version)
    {
        WriteIndex(m.Header.RawFlags);
        WriteIndex(m.Ints.Length);
        WriteIndex(m.Floats.Length);
        WriteIndex(m.Strings.Length);
        if (version >= 5) WriteIndex(m.Bytes.Length);
        WriteIndex(m.Types.Length);
        WriteIndex(m.Globals.Length);
        WriteIndex(m.Natives.Length);
        WriteIndex(m.Functions.Length);
        if (version >= 4) WriteIndex(m.Constants.Length);
        WriteIndex(m.EntryPoint);

        foreach (int i in m.Ints) WriteI32(i);
        foreach (double f in m.Floats) WriteF64(f);

        WriteStringPool(m.Strings);
        if (version >= 5) WriteBytesPool(m.Bytes);

        bool hasDebug = m.Header.Flags.HasFlag(HlFeatureFlags.HasDebugInfo);
        if (hasDebug)
        {
            WriteIndex(m.DebugFiles.Length);
            WriteStringPool(m.DebugFiles);
        }

        foreach (HlType t in m.Types) WriteType(t, version);

        foreach (int globalType in m.Globals) WriteUnsignedIndex(globalType);

        foreach (HlNative n in m.Natives)
        {
            WriteIndex(StringIndex(n.Lib));
            WriteIndex(StringIndex(n.Name));
            WriteIndex(TypeIndex(n.Type));
            WriteIndex(n.FunctionIndex);
        }

        foreach (HlFunction f in m.Functions) WriteFunction(f, version, hasDebug);

        if (version < 4) return;

        foreach (HlConstant c in m.Constants)
        {
            WriteIndex(c.GlobalIndex);
            WriteIndex(c.FieldTypes.Length);
            foreach (int fieldType in c.FieldTypes) WriteIndex(fieldType);
        }
    }

    // --- primitive encodings -------------------------------------------------

    private void WriteByte(byte b) => stream.WriteByte(b);

    private void WriteI32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BitConverter.TryWriteBytes(buf, value);
        stream.Write(buf);
    }

    private void WriteF64(double value)
    {
        Span<byte> buf = stackalloc byte[8];
        BitConverter.TryWriteBytes(buf, value);
        stream.Write(buf);
    }

    // v7's 16-byte build id. A module read from disk carries it verbatim; one
    // built in memory has none, and the format still requires the field.
    private void WriteBuildId(ImmutableArray<byte> buildId)
    {
        if (buildId.IsDefaultOrEmpty)
        {
            for (int i = 0; i < 16; i++) WriteByte(0);
            return;
        }

        if (buildId.Length != 16)
            throw new InvalidDataException($"A v7 build id is 16 bytes, got {buildId.Length}.");

        foreach (byte b in buildId) WriteByte(b);
    }

    // Variable-length sign-magnitude integer: one byte for 0..127, two bytes for
    // values within +-8191, four bytes beyond that. Matches the canonical form
    // hl_write_index emits.
    private void WriteIndex(int value)
    {
        if (value >= 0 && value < 0x80)
        {
            stream.WriteByte((byte)value);
            return;
        }

        bool negative = value < 0;
        // Negating int.MinValue overflows, so widen before taking the magnitude.
        uint magnitude = negative ? (uint)-(long)value : (uint)value;

        if (magnitude < 0x2000)
        {
            stream.WriteByte((byte)(0x80u | (negative ? 0x20u : 0u) | (magnitude >> 8)));
            stream.WriteByte((byte)magnitude);
            return;
        }

        stream.WriteByte((byte)(0xC0u | (negative ? 0x20u : 0u) | (magnitude >> 24)));
        stream.WriteByte((byte)(magnitude >> 16));
        stream.WriteByte((byte)(magnitude >> 8));
        stream.WriteByte((byte)magnitude);
    }

    private void WriteUnsignedIndex(int value)
    {
        if (value < 0)
            throw new InvalidDataException($"Negative index {value} where unsigned expected.");
        WriteIndex(value);
    }

    // --- pools ---------------------------------------------------------------

    // Total byte count, then the concatenated UTF-8 payloads each followed by a
    // NUL, then one length per entry.
    private void WriteStringPool(ImmutableArray<string> strings)
    {
        int total = 0;
        foreach (string s in strings) total += Utf8Length(s) + 1;

        WriteI32(total);

        foreach (string s in strings)
        {
            int byteCount = Utf8Length(s);
            if (_scratch.Length < byteCount) _scratch = new byte[byteCount];
            Encoding.UTF8.GetBytes(s, _scratch);
            stream.Write(_scratch, 0, byteCount);
            stream.WriteByte(0);
        }

        foreach (string s in strings) WriteUnsignedIndex(Utf8Length(s));
    }

    private static int Utf8Length(string s) => Encoding.UTF8.GetByteCount(s);

    // Total byte count, then the concatenated payloads, then the start offset of
    // every entry.
    private void WriteBytesPool(ImmutableArray<byte[]> bytes)
    {
        int total = 0;
        foreach (byte[] b in bytes) total += b.Length;

        WriteI32(total);
        foreach (byte[] b in bytes) stream.Write(b);

        int offset = 0;
        foreach (byte[] b in bytes)
        {
            WriteUnsignedIndex(offset);
            offset += b.Length;
        }
    }

    // --- types ---------------------------------------------------------------

    private void WriteType(HlType type, int version)
    {
        switch (type)
        {
            case PrimitiveType p:
                WriteUnsignedIndex((int)p.Kind);
                break;

            case FunctionType f:
                WriteUnsignedIndex(f.IsMethod ? 20 : 10);
                WriteByte((byte)f.ArgTypes.Length);
                foreach (int arg in f.ArgTypes) WriteUnsignedIndex(arg);
                WriteUnsignedIndex(f.ReturnType);
                break;

            case ObjectType o:
                WriteUnsignedIndex(o.IsStruct ? 21 : 11);
                WriteIndex(StringIndex(o.Name));
                WriteIndex(o.SuperIndex ?? -1);
                WriteUnsignedIndex(o.GlobalValue);
                WriteIndex(o.Fields.Length);
                WriteIndex(o.Protos.Length);
                WriteIndex(o.Bindings.Length);
                foreach (HlField f in o.Fields)
                {
                    WriteIndex(StringIndex(f.Name));
                    WriteUnsignedIndex(f.TypeIndex);
                }
                foreach (HlProto p in o.Protos)
                {
                    WriteIndex(StringIndex(p.Name));
                    WriteUnsignedIndex(p.FunctionIndex);
                    WriteIndex(p.PrototypeIndex);
                }
                foreach (HlBinding b in o.Bindings)
                {
                    WriteUnsignedIndex(b.FieldIndex);
                    WriteUnsignedIndex(b.FunctionIndex);
                }
                break;

            case VirtualType v:
                WriteUnsignedIndex(15);
                WriteUnsignedIndex(v.Fields.Length);
                foreach (HlField f in v.Fields)
                {
                    WriteIndex(StringIndex(f.Name));
                    WriteUnsignedIndex(f.TypeIndex);
                }
                break;

            case EnumType e:
                WriteUnsignedIndex(18);
                WriteIndex(StringIndex(e.Name));
                WriteUnsignedIndex(e.GlobalValue);
                WriteUnsignedIndex(e.Constructs.Length);
                foreach (HlEnumConstruct c in e.Constructs)
                {
                    WriteIndex(StringIndex(c.Name));
                    WriteUnsignedIndex(c.ParamTypes.Length);
                    foreach (int p in c.ParamTypes) WriteUnsignedIndex(p);

                    // v7: one 1-based string index per param, 0 = unnamed. A construct
                    // built without names still has to emit the zeros.
                    if (version >= 7)
                    {
                        for (int j = 0; j < c.ParamTypes.Length; j++)
                        {
                            int pn = j < c.ParamNames.Length ? c.ParamNames[j] : -1;
                            WriteUnsignedIndex(pn < 0 ? 0 : pn + 1);
                        }
                    }
                }
                break;

            case AbstractType a:
                WriteUnsignedIndex(17);
                WriteIndex(StringIndex(a.Name));
                break;

            case ReferenceType r:
                WriteUnsignedIndex(r.Kind switch
                {
                    ReferenceKind.Ref => 14,
                    ReferenceKind.Null => 19,
                    ReferenceKind.Packed => 22,
                    _ => throw new InvalidDataException($"Unknown reference kind {r.Kind}."),
                });
                WriteUnsignedIndex(r.InnerTypeIndex);
                break;

            default:
                throw new InvalidDataException($"Cannot serialize type {type?.GetType().Name ?? "null"}.");
        }
    }

    private int StringIndex(string name)
    {
        if (_stringIndex.TryGetValue(name, out int index)) return index;
        throw new InvalidDataException(
            $"String '{name}' is not present in the module's string pool; cannot serialize.");
    }

    private int TypeIndex(HlType type)
    {
        if (_typeIndex.TryGetValue(type, out int index)) return index;
        throw new InvalidDataException(
            $"{type?.GetType().Name ?? "null"} type is not present in the module's type table.");
    }

    // --- functions -----------------------------------------------------------

    private void WriteFunction(HlFunction f, int version, bool hasDebug)
    {
        WriteUnsignedIndex(TypeIndex(f.Type));
        WriteUnsignedIndex(f.FunctionIndex);
        WriteUnsignedIndex(f.Registers.Length);
        WriteUnsignedIndex(f.Instructions.Length);

        foreach (HlType reg in f.Registers) WriteUnsignedIndex(TypeIndex(reg));

        foreach (HlInstruction instr in f.Instructions) WriteInstruction(instr);

        // v7: the function's local name, 1-based string index (0 = none).
        if (version >= 7)
            WriteUnsignedIndex(f.LocalNameIndex < 0 ? 0 : f.LocalNameIndex + 1);

        if (!hasDebug) return;

        WriteDebugInfo(f.DebugInfo, f.Instructions.Length);

        if (version >= 3) WriteAssigns(f.Assigns, version);
    }

    private void WriteInstruction(HlInstruction instr)
    {
        WriteByte((byte)instr.Opcode);

        var ops = instr.Operands;
        int fixedCount = HlOpcodeLayout.OperandCount(instr.Opcode);

        if (fixedCount >= 0)
        {
            if (ops.Length != fixedCount)
                throw new InvalidDataException(
                    $"{instr.Opcode} takes {fixedCount} operands but {ops.Length} were supplied.");
            foreach (int op in ops) WriteIndex(op);
            return;
        }

        // Switch is the one variable-tail instruction whose offsets are unsigned.
        if (instr.Opcode == HlOpcode.Switch)
        {
            if (ops.Length < 2)
                throw new InvalidDataException("Switch needs at least a source register and a case count.");
            WriteUnsignedIndex(ops[0]);
            WriteUnsignedIndex(ops[1]);
            for (int i = 2; i < ops.Length; i++) WriteUnsignedIndex(ops[i]);
            return;
        }

        // Everything else is [dst, target, argCount, args...] with a raw-byte count.
        WriteIndex(ops.Length > 0 ? ops[0] : 0);
        WriteIndex(ops.Length > 1 ? ops[1] : 0);

        int argCount = Math.Max(0, ops.Length - 3);
        WriteByte((byte)argCount);
        for (int i = 0; i < argCount; i++) WriteIndex(ops[3 + i]);
    }

    // Per-instruction (file, line) pairs, run-length coded:
    //   bit0   - file change marker, followed by the file index
    //   bit1   - `count` ops at the current line, then advance by `delta`
    //   bit2   - advance by a delta and yield one op
    //   else   - three-byte absolute line
    //
    // A line change always costs a marker of its own, because the advance forms
    // also emit their op; a count marker then covers the rest of the run and
    // folds the *next* line's advance into its delta when it fits. That is the
    // exact shape Haxe's generator emits, which is what makes the round trip
    // byte-for-byte rather than merely equivalent.
    private void WriteDebugInfo(ImmutableArray<HlDebugInfo> info, int nops)
    {
        int i = 0;
        int curFile = -1;
        int curLine = 0;

        while (i < nops)
        {
            HlDebugInfo d = i < info.Length ? info[i] : new HlDebugInfo(curFile, curLine);

            if (d.FileIndex != curFile)
            {
                WriteByte((byte)((((d.FileIndex >> 8) << 1) | 1) & 0xFF));
                WriteByte((byte)(d.FileIndex & 0xFF));
                curFile = d.FileIndex;
            }

            int delta = d.Line - curLine;
            if (delta != 0)
            {
                if (delta > 0 && delta < 32)
                {
                    WriteByte((byte)((delta << 3) | 4));
                }
                else
                {
                    // Decoded as (c >> 3) | (b2 << 5) | (b3 << 13), so the low
                    // three bits of c are unused and the line spans c[3..7].
                    WriteByte((byte)((d.Line & 0x1F) << 3));
                    WriteByte((byte)((d.Line >> 5) & 0xFF));
                    WriteByte((byte)((d.Line >> 13) & 0xFF));
                }

                curLine = d.Line;
                i++;
                continue;
            }

            int count = 1;
            while (count < 15 && i + count < nops && i + count < info.Length && info[i + count] == d)
                count++;

            int nextLine = i + count < nops && i + count < info.Length
                ? info[i + count].Line
                : d.Line;
            int fold = nextLine - d.Line;
            if (fold is < 0 or > 3) fold = 0;

            WriteByte((byte)((fold << 6) | (count << 2) | 2));
            curLine = d.Line + fold;
            i += count;
        }
    }

    private void WriteAssigns(ImmutableArray<HlAssign> assigns, int version)
    {
        WriteUnsignedIndex(assigns.Length);
        foreach (HlAssign a in assigns)
        {
            WriteUnsignedIndex(a.NameIndex);
            WriteIndex(a.Position);
            if (version >= 6) WriteIndex(a.Assigned);
        }
    }
}