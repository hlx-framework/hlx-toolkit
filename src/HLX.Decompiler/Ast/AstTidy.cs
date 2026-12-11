namespace HLX.Decompiler;

/// <summary>
/// Small structural cleanups over a structured function, applied once before
/// printing.
/// </summary>
/// <remarks>
/// Each pass here removes a pair of statements the lowering necessarily produced
/// as two but the source wrote as one. They are cheap to state and easy to get
/// subtly wrong, so each lives next to a note on what it was doing instead.
/// </remarks>
public static class AstTidy
{
    /// <summary>Applies every pass.</summary>
    public static AstBlock Simplify(AstBlock root) => SimplifyBlock(root, root);

    private static AstBlock SimplifyBlock(AstBlock block, AstBlock root)
    {
        var kept = ImmutableArray.CreateBuilder<AstStatement>(block.Statements.Length);

        for (int i = 0; i < block.Statements.Length; i++)
        {
            AstStatement stmt = block.Statements[i];

            // HashLink allocates with `New` and constructs in a following call whose
            // result register is `Void`, so the argumented allocation is assigned to
            // the register `New` filled and the bare one is dead. Left in, the
            // statement is `new cdb.ConstLoader(); ... l = new cdb.ConstLoader(a, b,
            // c);` - which compiles, allocates twice, and is not what the source
            // said.
            //
            // The two are rarely adjacent. In `Const.reload` a `l = false` sits
            // between them, so the search skips ahead over statements that cannot
            // observe the half-built object.
            if (stmt is AstLeaf { Ir: AssignStatement bare } && bare.Target is RegisterExpr reg)
            {
                int consumed = FindConstructing(block, i, reg, out IrExpr? rebuilt);
                if (consumed > 0)
                {
                    kept.Add(new AstLeaf(new AssignStatement(reg, rebuilt!)));
                    i = consumed;
                    continue;
                }
            }

            kept.Add(Descend(stmt, root));
        }

        return kept.Count == block.Statements.Length && !ReferenceEquals(block, root)
            ? block
            : new AstBlock(kept.ToImmutable());
    }

    /// <summary>
    /// Looks past a bare allocation for the constructor that completes it.
    /// </summary>
    /// <returns>
    /// The index of the last statement consumed, or 0 when there is none - so a
    /// caller can use it directly as a loop bound.
    /// </returns>
    private static int FindConstructing(
        AstBlock block, int from, RegisterExpr reg, out IrExpr? rebuilt)
    {
        rebuilt = null;

        for (int j = from + 1; j < block.Statements.Length; j++)
        {
            // Only a plain assignment can be skipped. Anything with control flow in
            // it, or an expression statement, is a use we cannot see through.
            if (block.Statements[j] is not AstLeaf { Ir: AssignStatement next }) return 0;
            if (next.Target is not RegisterExpr target) return 0;

            if (target.Register == reg.Register)
            {
                // The allocation being completed - provided the type matches, so a
                // register genuinely reassigned to something else keeps both.
                if (next.Value is NewExpr { TypeName: var named } built
                    && bareTypeOf(block, from) == named)
                {
                    rebuilt = built;
                    return j;
                }
                return 0;
            }

            // A write to some other register. Harmless unless its value reads the
            // one being constructed.
            if (Reads(next.Value, reg.Register)) return 0;
        }

        return 0;
    }

    /// <summary>Whether an expression mentions a register.</summary>
    private static bool Reads(IrExpr expr, int reg)
    {
        var probe = new RegisterProbe(reg);
        probe.Visit(expr);
        return probe.Found;
    }

    private sealed class RegisterProbe(int reg) : IrExprWalker
    {
        public bool Found { get; private set; }

        protected override void OnRead(RegisterExpr r)
        {
            if (r.Register == reg) Found = true;
        }
    }

    /// <summary>The type a bare allocation at <paramref name="index"/> made.</summary>
    private static string? bareTypeOf(AstBlock block, int index) =>
        block.Statements[index] is AstLeaf { Ir: AssignStatement { Value: NewObjectExpr n } }
            ? ModuleEmitter.HaxeTypeName(n.Type)
            : null;

    /// <summary>Rebuilds a statement with its children simplified, if any changed.</summary>
    private static AstStatement Descend(AstStatement stmt, AstBlock root)
    {
        switch (stmt)
        {
            case AstBlock b:
            {
                AstBlock inner = SimplifyBlock(b, root);
                return ReferenceEquals(inner, b) ? stmt : inner;
            }

            case AstIf v:
            {
                AstBlock then = SimplifyBlock(v.Then, root);
                AstBlock? els = v.Else is null ? null : SimplifyBlock(v.Else, root);
                if (ReferenceEquals(then, v.Then) && ReferenceEquals(els, v.Else)) return stmt;
                return new AstIf(v.Condition, then, els);
            }

            case AstWhile v:
            {
                AstBlock body = SimplifyBlock(v.Body, root);
                return ReferenceEquals(body, v.Body) ? stmt : new AstWhile(v.Condition, body, v.Label);
            }

            case AstSwitch v:
            {
                var cases = ImmutableArray.CreateBuilder<AstSwitchCase>(v.Cases.Length);
                bool changed = false;
                foreach (AstSwitchCase c in v.Cases)
                {
                    AstBlock body = SimplifyBlock(c.Body, root);
                    changed |= !ReferenceEquals(body, c.Body);
                    cases.Add(new AstSwitchCase(c.Value, body));
                }
                return changed ? new AstSwitch(v.Scrutinee, cases.ToImmutable()) : stmt;
            }

            case AstTry v:
            {
                AstBlock body = SimplifyBlock(v.TryBody, root);
                AstBlock catchBody = SimplifyBlock(v.Catch.Body, root);
                if (ReferenceEquals(body, v.TryBody) && ReferenceEquals(catchBody, v.Catch.Body)) return stmt;
                return new AstTry(body, v.Catch with { Body = catchBody });
            }

            default:
                return stmt;
        }
    }
}