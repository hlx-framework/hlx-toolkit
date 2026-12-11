namespace HLX.Decompiler;

/// <summary>
/// Walks an <see cref="IrExpr"/> tree in evaluation order.
/// </summary>
/// <remarks>
/// <para>
/// Evaluation order is the whole point, and it is not the same as "children first".
/// For <c>x = x + 1</c> the right-hand side is evaluated before the store to
/// <c>x</c>, which is exactly why a fold of the first read into a declaration
/// produces <c>var x = x + 1</c> - a variable that reads itself.
/// </para>
/// <para>
/// Exists because no node exposes its children generically; without this every
/// consumer that needs to look inside an expression re-derives the same thirty-case
/// switch, and the misses are silent.
/// </para>
/// </remarks>
public class IrExprWalker
{
    /// <summary>A register used as a value.</summary>
    protected virtual void OnRead(RegisterExpr r) { }

    /// <summary>
    /// A register used as the target of a store. Called after the stored value has
    /// been visited, so an ordered walk sees a read-before-write for <c>x = x + 1</c>.
    /// </summary>
    protected virtual void OnWrite(RegisterExpr r) { }

    public virtual void Visit(IrExpr? expr)
    {
        switch (expr)
        {
            case null:
                break;

            case RegisterExpr r:
                OnRead(r);
                break;

            case BinaryExpr b:
                Visit(b.Left);
                Visit(b.Right);
                break;

            case UnaryExpr u:
                Visit(u.Operand);
                break;

            case FieldAccessExpr f:
                Visit(f.Target);
                break;

            case DynFieldAccessExpr d:
                Visit(d.Target);
                break;

            case MemoryAccessExpr m:
                Visit(m.Target);
                Visit(m.Index);
                break;

            case CallExpr c:
                VisitCallee(c.Callee);
                Visit(c.Args);
                break;

            case NewExpr n:
                Visit(n.Args);
                break;

            case CastExpr cast:
                Visit(cast.Operand);
                break;

            case TypeOfExpr t:
                Visit(t.Operand);
                break;

            case RefExpr r:
                Visit(r.Operand);
                break;

            case DerefExpr d:
                Visit(d.Operand);
                break;

            case EnumIndexExpr e:
                Visit(e.Operand);
                break;

            case EnumFieldExpr e:
                Visit(e.Operand);
                break;

            case MakeEnumExpr e:
                Visit(e.Args);
                break;

            // Literals, `this`, type values and raw text hold no operands.

            default:
                Visit(ImmutableArray<IrExpr>.Empty);
                break;
        }
    }

    /// <summary>Visits a list in order.</summary>
    public void Visit(IEnumerable<IrExpr>? exprs)
    {
        if (exprs is null) return;
        foreach (IrExpr e in exprs) Visit(e);
    }

    /// <summary>
    /// Visits the target of a store. Separate from <see cref="OnRead"/> because a
    /// walk that only reports reads cannot tell <c>x = 1</c> from a use of <c>x</c>
    /// that nothing ever assigns.
    /// </summary>
    public void VisitWrite(RegisterExpr r)
    {
        if (r is null) return;
        OnWrite(r);
    }

    /// <summary>
    /// A callee is not an expression - it is a resolved call target - so it needs
    /// its own entry point. Only a method reference has operands.
    /// </summary>
    public virtual void VisitCallee(CalleeRef? callee)
    {
        switch (callee)
        {
            case MethodRef mr: Visit(mr.Receiver); break;
            case ClosureCallRef cr: Visit(cr.ClosureExpr); break;
            default: break;
        }
    }
}