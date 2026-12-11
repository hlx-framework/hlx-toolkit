namespace HLX.Decompiler;

public abstract record IrExpr;

// A machine register. Name is the source-level variable the register holds at this
// point (HashLink reuses registers, so the same register can carry different names
// at different points); null when the module carried no debug info for it.
public sealed record RegisterExpr(int Register, HlType Type, string? Name = null) : IrExpr;
public sealed record IntLiteral(int Value) : IrExpr;
public sealed record FloatLiteral(double Value) : IrExpr;
public sealed record BoolLiteral(bool Value) : IrExpr;
public sealed record StringLiteral(string Value) : IrExpr;
public sealed record NullLiteral : IrExpr;
public sealed record BytesLiteral(int BytesIndex) : IrExpr;

public enum BinaryOp { Add, Sub, Mul, SDiv, UDiv, SMod, UMod, Shl, SShr, UShr, And, Or, Xor,
                        Lt, Lte, Gt, Gte, ULt, UGte, Eq, NotEq }
public sealed record BinaryExpr(BinaryOp Op, IrExpr Left, IrExpr Right) : IrExpr;

public enum UnaryOp { Neg, Not }
public sealed record UnaryExpr(UnaryOp Op, IrExpr Operand) : IrExpr;

public sealed record FieldAccessExpr(IrExpr Target, string FieldName, int FieldSlot) : IrExpr;
public sealed record ThisFieldAccessExpr(string FieldName, int FieldSlot) : IrExpr;
public sealed record DynFieldAccessExpr(IrExpr Target, string FieldName) : IrExpr;
// Name is the recovered name for the slot (see GlobalNames): the owning type's name
// where the type table links one, otherwise a synthesized g<slot>. Either way it is a
// stable identifier generated source can declare and reference.
public sealed record GlobalAccessExpr(int GlobalIndex, string? Name = null) : IrExpr;

public enum MemoryKind { I8, I16, Mem, Array }
public sealed record MemoryAccessExpr(IrExpr Target, IrExpr Index, MemoryKind Kind) : IrExpr;

public abstract record CalleeRef;
public sealed record StaticFuncRef(int FIndex, string DisplayName) : CalleeRef;
public sealed record MethodRef(IrExpr Receiver, int ProtoSlot, string DisplayName) : CalleeRef;
public sealed record ClosureCallRef(IrExpr ClosureExpr) : CalleeRef;
public sealed record CallExpr(CalleeRef Callee, ImmutableArray<IrExpr> Args) : IrExpr;

public sealed record ThisExpr(HlType? Type) : IrExpr;
public sealed record FuncRefExpr(int FIndex, string DisplayName) : IrExpr;   // a bare function referenced as a value (StaticClosure)
public sealed record NewObjectExpr(HlType Type) : IrExpr;

/// <summary>
/// <c>new T(args)</c>, recovered from a constructor reached through the static form.
/// </summary>
/// <remarks>
/// HashLink calls a constructor as an ordinary function whose first argument is the
/// freshly-allocated receiver, so the bytecode pushes one more value than the Haxe
/// constructor declares. Writing the call out as a call would name a member the
/// class does not have; <paramref name="TypeName"/> is the owner the callee's own
/// <c>Type::name</c> spelling already gave.
/// </remarks>
public sealed record NewExpr(string TypeName, ImmutableArray<IrExpr> Args) : IrExpr;

public enum CastKind { ToDyn, ToSFloat, ToUFloat, ToInt, SafeCast, UnsafeCast, ToVirtual }
public sealed record CastExpr(CastKind Kind, IrExpr Operand, HlType? TargetType) : IrExpr;

public sealed record TypeValueExpr(HlType Type) : IrExpr;
public sealed record TypeOfExpr(IrExpr Operand) : IrExpr;
public sealed record ArrayLengthExpr(IrExpr Operand) : IrExpr;
public sealed record RefExpr(IrExpr Operand) : IrExpr;
public sealed record DerefExpr(IrExpr Operand) : IrExpr;
public sealed record EnumAllocExpr(HlType EnumType) : IrExpr;
public sealed record EnumIndexExpr(IrExpr Operand) : IrExpr;
public sealed record EnumFieldExpr(IrExpr Operand, string CtorName, string FieldName) : IrExpr;
public sealed record MakeEnumExpr(string CtorName, ImmutableArray<IrExpr> Args) : IrExpr;

// Fallback for rarely-hit or unrecognized opcodes.
public sealed record RawExpr(string Text) : IrExpr;
