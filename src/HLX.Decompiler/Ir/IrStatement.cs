namespace HLX.Decompiler;

public abstract record IrStatement;

public sealed record AssignStatement(RegisterExpr Target, IrExpr Value) : IrStatement;
public sealed record ExprStatement(IrExpr Expr) : IrStatement;
public sealed record FieldAssignStatement(IrExpr Target, string FieldName, int FieldSlot, IrExpr Value) : IrStatement;
public sealed record ThisFieldAssignStatement(string FieldName, int FieldSlot, IrExpr Value) : IrStatement;
public sealed record DynFieldAssignStatement(IrExpr Target, string FieldName, IrExpr Value) : IrStatement;
// Name is the recovered name for the slot, matching GlobalAccessExpr.
public sealed record GlobalAssignStatement(int GlobalIndex, IrExpr Value, string? Name = null)
    : IrStatement;
public sealed record MemorySetStatement(IrExpr Target, IrExpr Index, IrExpr Value, MemoryKind Kind) : IrStatement;
public sealed record IncrStatement(RegisterExpr Target, bool IsIncrement) : IrStatement;
public sealed record SetEnumFieldStatement(IrExpr Target, int FieldSlot, IrExpr Value) : IrStatement;
public sealed record SetRefStatement(IrExpr Target, IrExpr Value) : IrStatement;
/// <param name="Value">The returned expression, or null for a void return.</param>
/// <param name="Discarded">
/// A void-returning call still has to happen. Haxe types the destination register
/// from the callee's return type, so a tail call to a void function lands in a void
/// register - dropping the operand would silently delete the call, so it is carried
/// here and printed as a statement before the return.
/// </param>
public sealed record ReturnStatement(IrExpr? Value, IrExpr? Discarded = null) : IrStatement;
public sealed record ThrowStatement(IrExpr Value, bool IsRethrow) : IrStatement;
public sealed record CommentStatement(string Text) : IrStatement;

/// <summary>
/// A HashLink <c>null_check</c>, rendered as a note naming the register as the
/// printer prints it.
/// </summary>
/// <remarks>
/// The register is carried rather than a formatted string because the identifier
/// belongs to the printer: it decides between a recovered name, <c>this</c>, and
/// <c>tmp&lt;n&gt;</c> based on options the lowering cannot see. Formatting it here
/// produced <c>assert r5</c> beside a variable the printer had called <c>tmp5</c>.
/// </remarks>
public sealed record NullCheckStatement(RegisterExpr Target) : IrStatement;
