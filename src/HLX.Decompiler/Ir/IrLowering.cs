namespace HLX.Decompiler;

using System.Diagnostics.CodeAnalysis;

// Control-transfer opcodes (jumps, Switch, Trap/EndTrap/Catch) return null:
// AstBuilder reconstructs them as If/While/Switch/Try from the CFG instead.
public sealed class IrLowering(
    HlFunction fn, HlModule module, IReadOnlyDictionary<int, string> funcNames,
    VariableNames? varNames = null, GlobalNames? globalNames = null)
{
    private static readonly HlType UnknownType = new AbstractType("?");

    // Offset of the instruction being lowered. Register names are resolved against
    // it, since one register can hold a different variable at each point.
    private int _offset;

    public IrStatement? Lower(HlInstruction instr)
    {
        _offset = instr.Offset;
        var ops = instr.Operands;

        switch (instr.Opcode)
        {
            case HlOpcode.Mov:    return Assign(ops[0], Use(ops[1]));
            case HlOpcode.Int:    return Assign(ops[0], IntVal(ops[1]));
            case HlOpcode.Float:  return Assign(ops[0], FloatVal(ops[1]));
            case HlOpcode.Bool:   return Assign(ops[0], new BoolLiteral(ops[1] != 0));
            case HlOpcode.Bytes:  return Assign(ops[0], new BytesLiteral(ops[1]));
            case HlOpcode.String: return Assign(ops[0], StrVal(ops[1]));
            case HlOpcode.Null:   return Assign(ops[0], new NullLiteral());

            case HlOpcode.Add:  return Assign(ops[0], new BinaryExpr(BinaryOp.Add, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Sub:  return Assign(ops[0], new BinaryExpr(BinaryOp.Sub, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Mul:  return Assign(ops[0], new BinaryExpr(BinaryOp.Mul, Use(ops[1]), Use(ops[2])));
            case HlOpcode.SDiv: return Assign(ops[0], new BinaryExpr(BinaryOp.SDiv, Use(ops[1]), Use(ops[2])));
            case HlOpcode.UDiv: return Assign(ops[0], new BinaryExpr(BinaryOp.UDiv, Use(ops[1]), Use(ops[2])));
            case HlOpcode.SMod: return Assign(ops[0], new BinaryExpr(BinaryOp.SMod, Use(ops[1]), Use(ops[2])));
            case HlOpcode.UMod: return Assign(ops[0], new BinaryExpr(BinaryOp.UMod, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Shl:  return Assign(ops[0], new BinaryExpr(BinaryOp.Shl, Use(ops[1]), Use(ops[2])));
            case HlOpcode.SShr: return Assign(ops[0], new BinaryExpr(BinaryOp.SShr, Use(ops[1]), Use(ops[2])));
            case HlOpcode.UShr: return Assign(ops[0], new BinaryExpr(BinaryOp.UShr, Use(ops[1]), Use(ops[2])));
            case HlOpcode.And:  return Assign(ops[0], new BinaryExpr(BinaryOp.And, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Or:   return Assign(ops[0], new BinaryExpr(BinaryOp.Or, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Xor:  return Assign(ops[0], new BinaryExpr(BinaryOp.Xor, Use(ops[1]), Use(ops[2])));
            case HlOpcode.Neg:  return Assign(ops[0], new UnaryExpr(UnaryOp.Neg, Use(ops[1])));
            case HlOpcode.Not:  return Assign(ops[0], new UnaryExpr(UnaryOp.Not, Use(ops[1])));
            case HlOpcode.Incr: return new IncrStatement(Reg(ops[0]), true);
            case HlOpcode.Decr: return new IncrStatement(Reg(ops[0]), false);

            case HlOpcode.Call0: return Called(ops[0], ops[1], []);
            case HlOpcode.Call1: return Called(ops[0], ops[1], [Use(ops[2])]);
            case HlOpcode.Call2: return Called(ops[0], ops[1], [Use(ops[2]), Use(ops[3])]);
            case HlOpcode.Call3: return Called(ops[0], ops[1], [Use(ops[2]), Use(ops[3]), Use(ops[4])]);
            case HlOpcode.Call4: return Called(ops[0], ops[1], [Use(ops[2]), Use(ops[3]), Use(ops[4]), Use(ops[5])]);
            case HlOpcode.CallN:
            {
                int dst = ops[0], fi = ops[1], oi = 2;
                return Called(dst, fi, CallArgs(ops, ref oi));
            }
            case HlOpcode.CallMethod:
            {
                if (ops.Length < 3) return new CommentStatement("CallMethod?");
                int dst = ops[0], slot = ops[1];
                var (recv, args) = CallArgsWithReceiver(ops, 2);
                if (recv < 0) return Assign(dst, new RawExpr($"<method:{slot}>()"));
                return Assign(dst, new CallExpr(new MethodRef(Use(recv), slot, ProtoNameOf(recv, slot)), args));
            }
            case HlOpcode.CallThis:
            {
                if (ops.Length < 3) return new CommentStatement("CallThis?");
                int dst = ops[0], slot = ops[1], oi = 2;
                var args = CallArgs(ops, ref oi);
                return Assign(dst, new CallExpr(new MethodRef(new ThisExpr(RegisterType(0)), slot, ThisProtoNameOf(slot)), args));
            }
            case HlOpcode.CallClosure:
            {
                int dst = ops[0], cl = ops[1], oi = 2;
                return Assign(dst, new CallExpr(new ClosureCallRef(Reg(cl)), CallArgs(ops, ref oi)));
            }

            // A bound method value prints identically to a field access in Haxe.
            case HlOpcode.StaticClosure:   return Assign(ops[0], new FuncRefExpr(ops[1], FuncNameOf(ops[1])));
            // `InstanceClosure dst, protoIdx, obj` carries a *proto index*, not a findex -
            // it names a method of the receiver's type. Looking it up in the function
            // table is why these closures came out as `fn#N`: a proto index is not a
            // findex, so the lookup missed and fell through to the debug-location
            // fallback. `VirtualClosure` already resolved via the receiver's proto
            // table, which is why one closure on the same field named a method and
            // its sibling did not.
            case HlOpcode.InstanceClosure:
            {
                // The proto table is the better source, but when the slot is out of
                // range it yields a bare `proto[N]` and nothing else. The findex
                // still resolves to a debug location, which is worth more than the
                // index, so the lookup falls back to it rather than discarding both.
                string name = ProtoNameOf(ops[2], ops[1]);
                if (name.StartsWith("proto[", StringComparison.Ordinal))
                    name = FuncNameOf(ops[1]);

                return Assign(ops[0], new FieldAccessExpr(Use(ops[2]), name, ops[1]));
            }
            case HlOpcode.VirtualClosure:  return Assign(ops[0], new FieldAccessExpr(Use(ops[1]), ProtoNameOf(ops[1], ops[2]), ops[2]));

            case HlOpcode.GetGlobal: return Assign(ops[0], Global(ops[1]));
            case HlOpcode.SetGlobal: return new GlobalAssignStatement(ops[0], Use(ops[1]), GlobalNameOf(ops[0]));
            case HlOpcode.Field:     return Assign(ops[0], new FieldAccessExpr(Use(ops[1]), FieldNameOf(ops[1], ops[2]), ops[2]));
            case HlOpcode.SetField:  return new FieldAssignStatement(Use(ops[0]), FieldNameOf(ops[0], ops[1]), ops[1], Use(ops[2]));
            case HlOpcode.GetThis:   return Assign(ops[0], new ThisFieldAccessExpr(FieldNameOf(0, ops[1]), ops[1]));
            case HlOpcode.SetThis:   return new ThisFieldAssignStatement(FieldNameOf(0, ops[0]), ops[0], Use(ops[1]));
            case HlOpcode.DynGet:    return Assign(ops[0], new DynFieldAccessExpr(Use(ops[1]), RawStrName(ops[2])));
            case HlOpcode.DynSet:    return new DynFieldAssignStatement(Use(ops[0]), RawStrName(ops[1]), Use(ops[2]));

            case HlOpcode.JTrue: case HlOpcode.JFalse: case HlOpcode.JNull: case HlOpcode.JNotNull:
            case HlOpcode.JSLt: case HlOpcode.JSGte: case HlOpcode.JSGt: case HlOpcode.JSLte:
            case HlOpcode.JULt: case HlOpcode.JUGte: case HlOpcode.JNotLt: case HlOpcode.JNotGte:
            case HlOpcode.JEq: case HlOpcode.JNotEq: case HlOpcode.JAlways:
                return null;

            case HlOpcode.ToDyn:      return Assign(ops[0], new CastExpr(CastKind.ToDyn, Use(ops[1]), null));
            case HlOpcode.ToSFloat:   return Assign(ops[0], new CastExpr(CastKind.ToSFloat, Use(ops[1]), null));
            case HlOpcode.ToUFloat:   return Assign(ops[0], new CastExpr(CastKind.ToUFloat, Use(ops[1]), null));
            case HlOpcode.ToInt:      return Assign(ops[0], new CastExpr(CastKind.ToInt, Use(ops[1]), null));
            case HlOpcode.SafeCast:   return Assign(ops[0], new CastExpr(CastKind.SafeCast, Use(ops[1]), RegisterType(ops[0])));
            case HlOpcode.UnsafeCast: return Assign(ops[0], new CastExpr(CastKind.UnsafeCast, Use(ops[1]), null));
            case HlOpcode.ToVirtual:  return Assign(ops[0], new CastExpr(CastKind.ToVirtual, Use(ops[1]), null));

            case HlOpcode.Label: return null;
            case HlOpcode.Ret:
            {
                // Always resolve the operand: for a void-typed register it is where a
                // tail call lives, and skipping it drops the call entirely.
                IrExpr operand = Use(ops[0]);
                return RegisterType(ops[0]) is PrimitiveType { Kind: PrimitiveKind.Void }
                    ? new ReturnStatement(null, operand)
                    : new ReturnStatement(operand);
            }
            case HlOpcode.Throw:    return new ThrowStatement(Use(ops[0]), false);
            case HlOpcode.Rethrow:  return new ThrowStatement(Use(ops[0]), true);
            case HlOpcode.Switch:   return null;
            // HashLink's `null_check`: a no-op in release, kept so a *debug* build can
            // report which variable was null. Haxe has no equivalent and emits these
            // itself, so they are compiler-generated rather than lines the source had.
            // A note is all that can be said of one.
            //
            // The register goes to the printer rather than being named here. The
            // lowering does not know whether the output declares locals, so its own
            // fallback said `r5` while the printer wrote `tmp5` beside it — a note
            // about a register that appears nowhere in the file, at 102,496 of the
            // 143,096 sites in this tree.
            case HlOpcode.NullCheck:
                return new NullCheckStatement(Reg(ops[0]));
            case HlOpcode.Trap:     return null;
            case HlOpcode.EndTrap:  return null;

            case HlOpcode.GetI8:    return Assign(ops[0], new MemoryAccessExpr(Use(ops[1]), Use(ops[2]), MemoryKind.I8));
            case HlOpcode.GetI16:   return Assign(ops[0], new MemoryAccessExpr(Use(ops[1]), Use(ops[2]), MemoryKind.I16));
            case HlOpcode.GetMem:   return Assign(ops[0], new MemoryAccessExpr(Use(ops[1]), Use(ops[2]), MemoryKind.Mem));
            case HlOpcode.GetArray: return Assign(ops[0], new MemoryAccessExpr(Use(ops[1]), Use(ops[2]), MemoryKind.Array));
            case HlOpcode.SetI8:    return new MemorySetStatement(Use(ops[0]), Use(ops[1]), Use(ops[2]), MemoryKind.I8);
            case HlOpcode.SetI16:   return new MemorySetStatement(Use(ops[0]), Use(ops[1]), Use(ops[2]), MemoryKind.I16);
            case HlOpcode.SetMem:   return new MemorySetStatement(Use(ops[0]), Use(ops[1]), Use(ops[2]), MemoryKind.Mem);
            case HlOpcode.SetArray: return new MemorySetStatement(Use(ops[0]), Use(ops[1]), Use(ops[2]), MemoryKind.Array);

            case HlOpcode.New:
            {
                var stmt = Assign(ops[0], new NewObjectExpr(RegisterType(ops[0]) ?? UnknownType));
                // Remember it: HashLink allocates and constructs in two instructions,
                // and the constructor call that follows carries the arguments.
                _freshAllocation = ops[0];
                return stmt;
            }
            case HlOpcode.ArraySize: return Assign(ops[0], new ArrayLengthExpr(Use(ops[1])));
            case HlOpcode.Type:      return Assign(ops[0], TypeAt(ops[1]) is { } t ? new TypeValueExpr(t) : new RawExpr($"type[{ops[1]}]"));
            case HlOpcode.GetType:   return Assign(ops[0], new TypeOfExpr(Use(ops[1])));
            case HlOpcode.GetTID:    return Assign(ops[0], new RawExpr($"{RName(ops[1])}.__id__"));
            case HlOpcode.Ref:       return Assign(ops[0], new RefExpr(Use(ops[1])));
            case HlOpcode.Unref:     return Assign(ops[0], new DerefExpr(Use(ops[1])));
            case HlOpcode.Setref:    return new SetRefStatement(Use(ops[0]), Use(ops[1]));

            case HlOpcode.MakeEnum:
            {
                if (ops.Length < 2) return new CommentStatement("MakeEnum?");
                int dst = ops[0], ctorIdx = ops[1], oi = 2;
                string ctor = EnumCtorNameOf(RegisterType(dst), ctorIdx);
                return Assign(dst, new MakeEnumExpr(ctor, CallArgs(ops, ref oi)));
            }
            case HlOpcode.EnumAlloc:
                return Assign(ops[0], new EnumAllocExpr(TypeAt(ops[1]) ?? UnknownType));
            case HlOpcode.EnumIndex:
                return Assign(ops[0], new EnumIndexExpr(Use(ops[1])));
            case HlOpcode.EnumField:
            {
                if (ops.Length < 4) return new CommentStatement("EnumField?");
                var enumType = RegisterType(ops[1]);
                string ctor = EnumCtorNameOf(enumType, ops[2]);
                string field = EnumFieldNameOf(enumType, ops[2], ops[3]);
                return Assign(ops[0], new EnumFieldExpr(Use(ops[1]), ctor, field));
            }
            case HlOpcode.SetEnumField:
                return new SetEnumFieldStatement(Use(ops[0]), ops[1], Use(ops[2]));

            case HlOpcode.Assert:    return new CommentStatement("assert");
            case HlOpcode.RefData:   return Assign(ops[0], new RawExpr($"{RName(ops[1])}.__data__"));
            case HlOpcode.RefOffset: return Assign(ops[0], new BinaryExpr(BinaryOp.Add, Use(ops[1]), new IntLiteral(ops.Length > 2 ? ops[2] : 0)));
            case HlOpcode.Nop:       return null;
            case HlOpcode.Prefetch:  return new CommentStatement($"prefetch {RName(ops[0])}");
            case HlOpcode.Asm:       return new CommentStatement($"asm({(ops.Length > 0 ? ops[0] : 0)}, {(ops.Length > 1 ? ops[1] : 0)}, {(ops.Length > 2 ? ops[2] : 0)})");
            case HlOpcode.Catch:     return null;

            default: return new CommentStatement(HlOpcodeInfo.Name(instr.Opcode));
        }
    }

    // Always expressed as the jump-taken outcome, never fallthrough.
    public IrExpr ConditionFromBranch(HlInstruction instr)
    {
        _offset = instr.Offset;
        var ops = instr.Operands;
        return instr.Opcode switch
        {
            HlOpcode.JTrue    => Use(ops[0]),
            HlOpcode.JFalse   => new UnaryExpr(UnaryOp.Not, Use(ops[0])),
            HlOpcode.JNull    => new BinaryExpr(BinaryOp.Eq, Use(ops[0]), new NullLiteral()),
            HlOpcode.JNotNull => new BinaryExpr(BinaryOp.NotEq, Use(ops[0]), new NullLiteral()),
            HlOpcode.JSLt     => new BinaryExpr(BinaryOp.Lt, Use(ops[0]), Use(ops[1])),
            HlOpcode.JSGte    => new BinaryExpr(BinaryOp.Gte, Use(ops[0]), Use(ops[1])),
            HlOpcode.JSGt     => new BinaryExpr(BinaryOp.Gt, Use(ops[0]), Use(ops[1])),
            HlOpcode.JSLte    => new BinaryExpr(BinaryOp.Lte, Use(ops[0]), Use(ops[1])),
            HlOpcode.JULt     => new BinaryExpr(BinaryOp.ULt, Use(ops[0]), Use(ops[1])),
            HlOpcode.JUGte    => new BinaryExpr(BinaryOp.UGte, Use(ops[0]), Use(ops[1])),
            HlOpcode.JNotLt   => new UnaryExpr(UnaryOp.Not, new BinaryExpr(BinaryOp.Lt, Use(ops[0]), Use(ops[1]))),
            HlOpcode.JNotGte  => new UnaryExpr(UnaryOp.Not, new BinaryExpr(BinaryOp.Gte, Use(ops[0]), Use(ops[1]))),
            HlOpcode.JEq      => new BinaryExpr(BinaryOp.Eq, Use(ops[0]), Use(ops[1])),
            HlOpcode.JNotEq   => new BinaryExpr(BinaryOp.NotEq, Use(ops[0]), Use(ops[1])),
            _ => throw new ArgumentException($"{instr.Opcode} is not a conditional branch", nameof(instr))
        };
    }

    public IrExpr SwitchScrutinee(HlInstruction instr)
    {
        _offset = instr.Offset;
        return Use(instr.Operands[0]);
    }

    public RegisterExpr Register(int i) => Reg(i);

    private AssignStatement Assign(int dst, IrExpr value) => new(Reg(dst), value);

    /// <summary>A register as a destination. Never inlined - it is being written.</summary>
    private RegisterExpr Reg(int i) => new(i, RegisterType(i) ?? UnknownType, varNames?.NameAt(i, _offset));

    /// <summary>
    /// A register in operand position: the inlined expression when a single-use
    /// definition is pending, otherwise the register itself.
    /// </summary>
    private IrExpr Use(int i)
    {
        if (_fused is not null && _fused.Remove(i, out IrExpr? fused)) return fused;
        return Reg(i);
    }

    // --- expression recovery -------------------------------------------------
    //
    // Definitions whose result is read exactly once, by an instruction close enough
    // behind them to move it into, are not statements at all - they are operands of
    // the instruction that consumes them. That is what turns
    //     r3 = 2.5;
    //     r2 = r2 + r3;
    // into `r2 = r2 + 2.5`, and it is the difference between a rename of the same
    // three-address code and an expression tree.

    // Registers whose definition is currently held back awaiting its single use.
    private Dictionary<int, IrExpr>? _fused;

    /// <summary>
    /// Lowers a run of instructions, folding single-use definitions into the
    /// instruction that consumes them.
    /// </summary>
    /// <remarks>
    /// Folding is deliberately confined to a single run. A value defined in one basic
    /// block and read in another cannot be moved across the boundary - the register
    /// may be redefined in between - so such definitions stay ordinary assignments.
    /// HashLink's block layout makes that rare, and guessing would be far worse than
    /// leaving the statement in place.
    ///
    /// Anything held back and never consumed - dead code, or a use this pass skipped -
    /// is still emitted, so no instruction silently disappears.
    /// </remarks>
    public IReadOnlyList<IrStatement> LowerSequence(
        ImmutableArray<HlInstruction> instructions, DefUse defUse)
    {
        if (instructions.IsEmpty) return [];

        var statements = new List<IrStatement>(instructions.Length);
        int first = instructions[0].Offset;
        int last = instructions[^1].Offset;

        _fused = [];
        try
        {
            foreach (HlInstruction instr in instructions)
            {
                int index = instr.Offset;
                int dst = defUse.Defined(index);

                // This instruction overwrites the register, so anything held back for
                // it can no longer be inlined - emit it now, before the new value.
                if (dst >= 0 && _fused.Remove(dst, out IrExpr? shadowed))
                    statements.Add(new AssignStatement(Reg(dst), shadowed));

                _offset = index;

                int use = dst >= 0 ? defUse.SingleUseOf(dst) : -1;
                bool inline = use >= first && use <= last
                    && defUse.CanInlineInto(fn, index, use);

                IrStatement? stmt = Lower(instr);

                if (inline && stmt is AssignStatement { Value: not RawExpr })
                {
                    // Counted as *present*, not as a statement: the value is not lost,
                    // it is carried into its consumer's expression. Measuring loss by
                    // comparing instruction count to statement count therefore counts
                    // every fused definition as a loss, and most definitions are fused.
                    _fused[dst] = ((AssignStatement)stmt).Value;
                    Fused++;
                    continue;
                }

                if (stmt is not null) { statements.Add(stmt); Emitted++; }
                else if (IsStructuralTransfer(instr.Opcode)) Structural++;
                else Lost++;
            }

            foreach (var (reg, value) in _fused)
                statements.Add(new AssignStatement(Reg(reg), value));

            return statements;
        }
        finally
        {
            _fused = null;
        }
    }

    /// <summary>
    /// What <see cref="LowerSequence"/> did with each instruction.
    /// </summary>
    /// <remarks>
    /// Needed because the three outcomes are not comparable by statement count. A
    /// definition whose value is inlined into its consumer produces no statement and
    /// loses nothing; an instruction that lowers to null has produced no
    /// representation of any kind. Only the second is loss, and counting the first as
    /// loss made the number meaningless.
    /// </remarks>
    public int Emitted { get; private set; }
    public int Fused { get; private set; }

    /// <summary>Instructions that lowered to nothing because the CFG will carry them.</summary>
    public int Structural { get; private set; }

    /// <summary>Instructions that lowered to nothing with nothing standing in for them.</summary>
    public int Lost { get; private set; }

    /// <summary>
    /// Whether a null lowering is expected, because <c>AstBuilder</c> reconstructs
    /// the instruction from the control-flow graph instead.
    /// </summary>
    /// <remarks>
    /// Counting these as loss made <c>hxsl.Dce::mapExpr</c> report 2,459 lost
    /// instructions when 2,224 of them are jumps. The function emits 15,790 lines from
    /// 13,339 instructions - it is not losing anything, it is branching.
    /// </remarks>
    private static bool IsStructuralTransfer(HlOpcode op) => op is
        HlOpcode.JAlways or HlOpcode.JEq or HlOpcode.JFalse or HlOpcode.JNotEq
        or HlOpcode.JNotGte or HlOpcode.JNotLt or HlOpcode.JNotNull or HlOpcode.JNull
        or HlOpcode.JSGt or HlOpcode.JSGte or HlOpcode.JSLt or HlOpcode.JSLte
        or HlOpcode.JTrue or HlOpcode.JUGte or HlOpcode.JULt
        or HlOpcode.Switch or HlOpcode.Trap or HlOpcode.EndTrap or HlOpcode.Catch
        or HlOpcode.Label;

    private GlobalAccessExpr Global(int slot) => new(slot, GlobalNameOf(slot));

    private string? GlobalNameOf(int slot) => globalNames?.NameOf(slot);

    private HlType? RegisterType(int i) => (uint)i < (uint)fn.Registers.Length ? fn.Registers[i] : null;

    private HlType? TypeAt(int ti) => (uint)ti < (uint)module.Types.Length ? module.Types[ti] : null;

    private IrExpr IntVal(int idx) =>
        (uint)idx < (uint)module.Ints.Length ? new IntLiteral(module.Ints[idx]) : new RawExpr($"int[{idx}]");

    private IrExpr FloatVal(int idx) =>
        (uint)idx < (uint)module.Floats.Length ? new FloatLiteral(module.Floats[idx]) : new RawExpr($"float[{idx}]");

    private IrExpr StrVal(int idx) =>
        (uint)idx < (uint)module.Strings.Length ? new StringLiteral(module.Strings[idx]) : new RawExpr($"str[{idx}]");

    private string RawStrName(int idx) =>
        (uint)idx < (uint)module.Strings.Length ? module.Strings[idx] : $"str[{idx}]";

    private string RName(int i) => $"r{i}";

    // Field and proto slots are flattened across the whole super chain, so a lookup
    // that stops at the receiver's own table misses every inherited member - which is
    // most of them for a deep hierarchy.
    private string FieldNameOf(int regIdx, int slot)
    {
        if ((uint)regIdx >= (uint)fn.Registers.Length) return $"field[{slot}]";

        switch (fn.Registers[regIdx])
        {
            case ObjectType o: return FlattenedFieldName(o, slot, $"field[{slot}]");

            case VirtualType v:
                return (uint)slot < (uint)v.Fields.Length ? v.Fields[slot].Name : $"field[{slot}]";

            default:
                // No debug name for this slot. The bytecode accesses by index,
                // but Haxe has no syntax for "slot N of this type", so it is
                // marked as unresolved rather than emitted as invalid syntax.
                return $"/* field[{slot}] */";
        }
    }

    /// <summary>
    /// A field's name from a flattened slot.
    /// <para>
    /// HashLink lays a class's fields out base-first: every inherited field occupies
    /// a lower slot than any field the subclass declares. Searching from the
    /// derived type downward therefore finds the wrong field - or none - for every
    /// inherited slot, which is most of them in a deep hierarchy. The search has to
    /// start at the root and consume each level's table as it goes.
    /// </para>
    /// </summary>
    private string FlattenedFieldName(ObjectType type, int slot, string unresolved) =>
        ResolveFlattened(type, slot, t => t.Fields, f => f.Name, unresolved);

    /// <summary>
    /// Resolves a flattened slot against a hierarchy laid out base-first.
    /// <para>
    /// The chain has to be collected from the receiver up and then walked back
    /// down, because the walk follows the *layout* order rather than the super
    /// links - which only run the other way. Checking from the root consumes each
    /// level's table in turn; the level a slot falls in is the first where the
    /// running remainder is still in range.
    /// </para>
    /// </summary>
    private string ResolveFlattened<T>(
        ObjectType type, int slot,
        Func<ObjectType, ImmutableArray<T>> table, Func<T, string> nameOf,
        string unresolved)
    {
        var chain = new List<ObjectType>();
        for (HlType? cur = type; cur is ObjectType level; cur = SuperOf(level))
            chain.Add(level);
        chain.Reverse();

        int remaining = slot;
        foreach (ObjectType level in chain)
        {
            ImmutableArray<T> entries = table(level);
            if ((uint)remaining < (uint)entries.Length) return nameOf(entries[remaining]);
            remaining -= entries.Length;
        }

        return unresolved;
    }

    private HlType? SuperOf(ObjectType type) =>
        type.SuperIndex is int s && (uint)s < (uint)module.Types.Length ? module.Types[s] : null;

    private string ProtoNameOf(int regIdx, int slot)
    {
        if ((uint)regIdx >= (uint)fn.Registers.Length) return $"proto[{slot}]";

        return fn.Registers[regIdx] switch
        {
            ObjectType o => FlattenedProtoName(o, slot),
            _ => $"proto[{slot}]",
        };
    }

    /// <summary>
    /// A proto's name from a flattened slot. Protos are laid out base-first for the
    /// same reason fields are, so this walks to the root of the chain first; the
    /// previous version searched from the derived type and so missed every
    /// inherited method - which for a deep hierarchy is most of them.
    /// </summary>
    private string FlattenedProtoName(ObjectType type, int slot) =>
        ResolveFlattened(type, slot, t => t.Protos, p => p.Name, $"proto[{slot}]");

    private string ThisProtoNameOf(int slot) =>
        fn.Registers.IsEmpty ? $"proto[{slot}]"
            : fn.Registers[0] is ObjectType o ? FlattenedProtoName(o, slot)
            : $"proto[{slot}]";

    // ModuleNames.FunctionNames covers protos, companion bindings and natives, whose
    // findexes interleave with compiled functions. Callers must pass that dictionary
    // rather than one pre-filled with a fn#N fallback, which would mask the natives.
    private string FuncNameOf(int fi) =>
        funcNames.TryGetValue(fi, out var n) ? n : $"fn#{fi}";

    private StaticFuncRef StaticRef(int fi) => new(fi, FuncNameOf(fi));

    /// <summary>
    /// A call, and where its result goes.
    /// </summary>
    /// <remarks>
    /// Usually the destination register. A constructor is the exception: HashLink
    /// allocates with <c>New</c> and then calls the constructor with the result
    /// register left as <c>Void</c>, so the argumented allocation has to land on the
    /// register <c>New</c> filled. Assigned to the <c>Void</c> result instead, it was
    /// dropped whole - and the arguments with it, leaving
    /// <c>new cdb.ConstLoader()</c> where the source said
    /// <c>new ConstLoader(root, resolveRef, safeLoad)</c>.
    /// </remarks>
    private IrStatement Called(int dst, int fi, ImmutableArray<IrExpr> args)
    {
        IrExpr value = Call(fi, args);

        _freshAllocation = null;
        if (_constructorTarget is int reg)
        {
            _constructorTarget = null;
            return Assign(reg, value);
        }

        return Assign(dst, value);
    }

    // The register a `New` filled and no later instruction has replaced.
    private int? _freshAllocation;

    // The register a constructor's argumented allocation belongs to, set by `Call`.
    private int? _constructorTarget;

    // A static call, or the stdlib operator it was lowered from.
    private IrExpr Call(int fi, ImmutableArray<IrExpr> args)
    {
        string name = FuncNameOf(fi);

        // `Call` is HashLink's static form, and a constructor is reached through it
        // like any other function - with the freshly-allocated receiver pushed as an
        // ordinary first argument. A void callee whose first register is the very type
        // its name is qualified by is therefore an allocation, and the Haxe spelling
        // is `new T(args)` minus that receiver. Written as a call it named a member
        // the class never declared: 12,328 sites of `Type.field_4_(self, x, y, z)`.
        // The stdlib's collections are reached the same way a constructor is - statically,
        // receiver first - and several of their methods take the receiver as an
        // ordinary argument. Checked *before* the allocation test, because a void
        // method like `StringMap.set` satisfies it exactly as well as a constructor
        // does, and taking this path first rendered 1,340 sites of
        // `new haxe.ds.StringMap(key, value)`.
        if (Idioms.Resolve(name, args) is IrExpr idiom) return idiom;

        if (args.Length > 0 && IsStaticAllocation(fi, name))
        {
            // A constructor runs after the allocation, in its own instruction, and
            // writes nothing: the result register is `Void`. Recording the register
            // the allocation filled is what keeps the arguments at all - assigned to
            // the `Void` result they were dropped, and `Const.reload` came out
            // allocating a `ConstLoader` with none.
            if (_freshAllocation is int reg && args[0] is RegisterExpr recv && recv.Register == reg)
                _constructorTarget = reg;

            return new NewExpr(OwnerOf(name), args.Slice(1, args.Length - 1));
        }

        // The owner's own instance method, called through the static form with the
        // receiver pushed as an ordinary first argument. `reloadConsts` sits in
        // `ConstLoader`'s proto table, so the module says instance, while the call
        // arrives as `CallN Owner::member, recv, ...` - receiver included, the way
        // only a static would be. Written as a static call, Haxe rejects it: static
        // access to an instance field is not allowed.
        //
        // The test is the proto table, not the shape: a *static* of the same class
        // also takes the receiver first, and it must stay a static call.
        if (args.Length > 0 && TryInstanceCall(fi, name, args, out IrExpr? instance) && instance is not null)
            return instance;

        return new CallExpr(new StaticFuncRef(fi, name), args);
    }

    /// <summary>
    /// Whether a statically-called function is an instance method of its own owner,
    /// reached with the receiver as the first argument.
    /// </summary>
    private bool TryInstanceCall(int fi, string name, ImmutableArray<IrExpr> args, [NotNullWhen(true)] out IrExpr? call)
    {
        call = null;
        if (!_functionsByIndex!.TryGetValue(fi, out HlFunction? f)) return false;

        string owner = OwnerOf(name);
        string member = name.Length > owner.Length + 2 ? name[(owner.Length + 2)..] : "";

        // Only a proto the owner itself declares. An inherited one belongs to the
        // base class, and naming it on the derived type would still be legal - but
        // the argument shape would not tell us, so leave those alone.
        _typesByName ??= module.Types
            .OfType<ObjectType>()
            .GroupBy(t => t.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        if (!_typesByName.TryGetValue(owner, out ObjectType? self)) return false;

        int slot = -1;
        for (int i = 0; i < self.Protos.Length; i++)
            if (self.Protos[i].FunctionIndex == fi && self.Protos[i].Name == member)
            { slot = self.Protos[i].PrototypeIndex >= 0 ? self.Protos[i].PrototypeIndex : i; break; }

        if (slot < 0) return false;

        // The first argument must actually be that type, or this is a static that
        // merely happens to sit in the same class.
        if (args[0] is not RegisterExpr { Type: ObjectType recv } || recv.Name != owner) return false;

        // The receiver is an ordinary argument here, not the `this` of a `CallThis`.
        // The display name is the bare member: the receiver already supplies the
        // qualifier, and `recv.Owner.member` names a type inside a value.
        call = new CallExpr(
            new MethodRef(args[0], slot, member),
            args.Slice(1, args.Length - 1));
        return true;
    }

    // type name -> the type. Built once, on first use.
    private Dictionary<string, ObjectType>? _typesByName;

    /// <summary>
    /// Whether a statically-called function is really a constructor. The qualifier is
    /// checked against the callee's own receiver register, so a genuine method call
    /// (which arrives through <c>CallThis</c>, not here) cannot be mistaken for one.
    /// </summary>
    // module.Functions is a flat list, not an index by findex. Built once, on first
    // use: a linear scan per call would be quadratic over a module this size.
    private Dictionary<int, HlFunction>? _functionsByIndex;

    private bool IsStaticAllocation(int fi, string name)
    {
        // Grouped rather than ToDictionary directly: a findex can appear more than
        // once in a malformed module, and throwing here would lose the whole module.
        _functionsByIndex ??= module.Functions
            .GroupBy(f => f.FunctionIndex)
            .ToDictionary(g => g.Key, g => g.First());

        if (!_functionsByIndex.TryGetValue(fi, out HlFunction? f)) return false;
        if ((uint)f.Type.ReturnType >= (uint)module.Types.Length) return false;
        if (module.Types[f.Type.ReturnType] is not PrimitiveType { Kind: PrimitiveKind.Void }) return false;
        if (f.Registers.Length == 0 || f.Registers[0] is not ObjectType self) return false;

        // The qualifier alone is the test, and deliberately so: the callee's own name
        // cannot be required to be `new`, because for an impl class like
        // `h3d.VectorImpl` the companion binding has no recovered name and resolves to
        // `field[4]`. Requiring the literal string put all 12,328 of those back.
        if (!name.StartsWith(self.Name + "::", StringComparison.Ordinal)) return false;

        // Shape alone still catches void statics that happen to take their owner
        // first - `ConstLoader.reloadConsts(root, name, refs, safeLoad)` does, and
        // was rendered `new ConstLoader(...)`, which does not compile. The
        // discriminator that separates them is the companion's *binding table*: a
        // constructor is reachable as a binding of its class, and a plain static
        // method is not.
        //
        // `cdb.$ConstLoader`'s four bindings are its constructor and three statics,
        // and `reloadConsts` is in none of them. Neither class here has a usable
        // binding *name* - all four point past the field table - so membership is the
        // only signal available.
        return IsBoundTo(self.Name, fi);
    }

    // findex -> the companions that bind it. Built once, on first use.
    private Dictionary<int, List<ObjectType>>? _boundTo;

    private bool IsBoundTo(string owner, int fi)
    {
        _boundTo ??= module.Types
            .OfType<ObjectType>()
            .Where(t => t.Bindings.Length > 0)
            .SelectMany(t => t.Bindings.Select(b => (Type: t, b.FunctionIndex)))
            .GroupBy(x => x.FunctionIndex)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Type).ToList());

        // A class with no companion bindings has no constructors at all, so nothing
        // reached through the static form can be one.
        if (!_boundTo.TryGetValue(fi, out List<ObjectType>? owners)) return false;

        return owners.Any(t => string.Equals(t.Name, owner, StringComparison.Ordinal)
            || string.Equals(
                Core.Analysis.ModuleNames.CompanionNameOf(owner), t.Name, StringComparison.Ordinal));
    }

    private static string OwnerOf(string qualifiedName)
    {
        int sep = qualifiedName.IndexOf("::", StringComparison.Ordinal);
        return sep < 0 ? qualifiedName : qualifiedName[..sep];
    }

    private ImmutableArray<IrExpr> CallArgs(ImmutableArray<int> ops, ref int oi)
    {
        if (oi >= ops.Length) return [];
        int cnt = ops[oi++];
        var builder = ImmutableArray.CreateBuilder<IrExpr>(cnt);
        for (int j = 0; j < cnt && oi < ops.Length; j++)
            builder.Add(Use(ops[oi++]));
        return builder.ToImmutable();
    }

    private (int Receiver, ImmutableArray<IrExpr> Args) CallArgsWithReceiver(ImmutableArray<int> ops, int oi)
    {
        if (oi >= ops.Length) return (-1, []);
        int cnt = ops[oi++];
        int recv = cnt > 0 && oi < ops.Length ? ops[oi++] : -1;
        var builder = ImmutableArray.CreateBuilder<IrExpr>(Math.Max(0, cnt - 1));
        for (int j = 1; j < cnt && oi < ops.Length; j++)
            builder.Add(Use(ops[oi++]));
        return (recv, builder.ToImmutable());
    }

    private static string EnumCtorNameOf(HlType? type, int ctorIdx) =>
        type is EnumType e && (uint)ctorIdx < (uint)e.Constructs.Length ? e.Constructs[ctorIdx].Name : $"ctor[{ctorIdx}]";

    private static string EnumFieldNameOf(HlType? type, int ctorIdx, int fieldIdx) =>
        type is EnumType e
        && (uint)ctorIdx < (uint)e.Constructs.Length
        && (uint)fieldIdx < (uint)e.Constructs[ctorIdx].ParamTypes.Length
            ? $"param{fieldIdx}"
            : $"field[{fieldIdx}]";
}
