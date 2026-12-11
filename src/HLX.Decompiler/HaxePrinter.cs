namespace HLX.Decompiler;

public enum PrintedLineKind { Label, Code, Comment }

public sealed record PrintedLine(string Text, PrintedLineKind Kind);

/// <summary>Knobs for rendering. The defaults suit a viewer; the emitter wants
/// declarations.</summary>
public sealed record PrintOptions
{
    /// <summary>
    /// Emit a <c>var</c> on a variable's first assignment instead of a bare
    /// assignment, so the output stands alone instead of referring to undeclared
    /// names. A register the debug info never named gets a <c>tmp&lt;n&gt;</c>
    /// identifier, since a multi-use temporary still has to be declared somewhere.
    /// </summary>
    public bool DeclareLocals { get; init; }

    /// <summary>
    /// Global slots stored to somewhere in the module.
    /// </summary>
    /// <remarks>
    /// A slot outside this set holds whatever the runtime loader left in it — for a
    /// reference type, null — so reading it is a read of null however the global is
    /// named. Rendering the name instead claims a value the bytecode never carried.
    /// </remarks>
    public IReadOnlySet<int> WrittenGlobals { get; init; } = new HashSet<int>();

    /// <summary>Names already in scope (parameters), so they are not re-declared.</summary>
    public IReadOnlySet<string> PreDeclared { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The register holding the receiver, which prints as <c>this</c> rather than as
    /// a variable. -1 for a static, which has no receiver.
    /// </summary>
    public int ThisRegister { get; init; } = -1;

    /// <summary>
    /// Render for a Haxe compiler rather than for reading. Function names arrive as
    /// <c>Type::member</c>, which is a disassembly convention - Haxe spells a static
    /// call <c>Type.member(...)</c> and reserves <c>::</c> for enum constructors.
    /// </summary>
    public bool HaxeSyntax { get; init; }

    /// <summary>
    /// Renders a function the bytecode does not name as a Haxe arrow function,
    /// written where it is used. The printer has no module to decompile the body
    /// with, so the emitter supplies one; returning null falls back to a name.
    /// </summary>
    public Func<FuncRefExpr, string?>? AnonymousFunctionLiteral { get; init; }

    /// <summary>
    /// The name to call for a callee no type binds, by findex. Registering it for
    /// declaration is the renderer's job; returning null falls back to the
    /// unresolved marker.
    /// </summary>
    /// <remarks>
    /// A function *referenced* as a value was written inline. One *called* was not,
    /// and the difference cost correctness rather than readability: the result was
    /// replaced by <c>null</c>, so a value the bytecode had already computed was
    /// thrown away — 9,068 sites, 8,836 of them one stdlib helper.
    /// <para>
    /// Inlining the body would be wrong too. The original bytecode calls one shared
    /// helper; a body pasted at each call site recompiles to a module with N copies
    /// of it and no call. A named declaration with the body keeps the call.
    /// </para>
    /// </remarks>
    public Func<int, string?>? UnresolvedCallName { get; init; }

    /// <summary>
    /// Declare locals at function scope rather than where they are first assigned.
    /// Haxe scopes <c>var</c> to its block, so a local first assigned inside an
    /// <c>if</c> and read after it would not resolve.
    /// </summary>
    public bool HoistLocals { get; init; }


    /// <summary>
    /// Global slots that are not really variables, mapped to the text to print at
    /// their use site.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two kinds of global hold a value no instruction ever stores, so they have no
    /// declaration to recover - only an expression to put back where it was read:
    /// </para>
    /// <list type="bullet">
    /// <item>A <b>class reference</b>. Haxe compiles <c>Data.root</c> by caching the
    /// <c>Data</c> class object in a global. Nothing stores it, so the source's
    /// <c>Data.root</c> came back as <c>g1273.root</c> plus a declaration saying the
    /// slot was never initialised.</item>
    /// <item>A <b>string literal</b>. The module's constant table names 24,170 of
    /// them. <c>Const.get</c> threw <c>g1282 + id</c> where the source wrote
    /// <c>"Invalid constant value: " + id</c>.</item>
    /// </list>
    /// <para>
    /// That a class-valued slot really does hold the class object is read off the
    /// module rather than assumed. <c>h3d/Engine.hx</c> assigns
    /// <c>g57.CURRENT = this</c>, where <c>CURRENT</c> is a static of <c>Engine</c>
    /// and no instruction anywhere stores global 57 - so the loader must fill it
    /// with the <c>Engine</c> class object, or the game would fault on startup. A
    /// companion-typed slot nothing writes therefore has exactly one possible value.
    /// </para>
    /// <para>
    /// Only slots nothing writes appear here. A global the game's own code stores
    /// holds a real value, and substituting an expression for it would quietly
    /// change behaviour.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<int, string> InlinedGlobals { get; init; }
        = new Dictionary<int, string>();
}

// Pure text formatting over the AST; control-flow decisions are AstBuilder's job.
// The defaults render a faithful register-level dump for the viewer; the emitter
// passes PrintOptions to get declarations instead.
public sealed class HaxePrinter(PrintOptions? options = null)
{
    // Names introduced by a `var`, so a later write is a plain assignment rather
    // than a duplicate declaration.
    private readonly HashSet<string> _declared = new(StringComparer.Ordinal);

    private readonly PrintOptions _options = options ?? new PrintOptions();

    /// <summary>
    /// Global slots the body referenced that no type declares. The emitter declares
    /// a placeholder for each, so a reference resolves instead of naming nothing.
    /// </summary>
    public IReadOnlyCollection<int> UnresolvedGlobals => _unresolvedGlobals;

    private readonly SortedSet<int> _unresolvedGlobals = [];

    // Names that must be declared at function scope, found by a pre-pass.
    private readonly HashSet<string> _hoisted = new(StringComparer.Ordinal);

    public static IReadOnlyList<PrintedLine> Print(AstBlock root) => new HaxePrinter().PrintTo(root);

    public IReadOnlyList<PrintedLine> PrintTo(AstBlock root)
    {
        foreach (string name in _options.PreDeclared) _declared.Add(name);

        if (_options.HoistLocals)
        {
            CollectHoisted(root, 0);
            CollectReadBeforeWrite(root);
        }

        var sink = new List<PrintedLine>();

        // Hoisted declarations go first, without an initializer: the assignment that
        // gives the value stays where the bytecode put it. The type is `Dynamic`
        // rather than inferred, because a bare `var x;` infers `Unknown` and then
        // rejects the very assignment it was hoisted to receive.
        foreach (string name in _hoisted)
        {
            _declared.Add(name);
            sink.Add(new PrintedLine($"var {name}:Dynamic;", PrintedLineKind.Code));
        }

        PrintBlock(root, 0, sink);
        return sink;
    }

    /// <summary>
    /// Finds variables assigned inside a nested block. Haxe scopes <c>var</c> to its
    /// block, so such a local would be out of scope wherever it is read later.
    /// </summary>
    private void CollectHoisted(AstBlock block, int depth)
    {
        foreach (AstStatement stmt in block.Statements)
            CollectHoisted(stmt, depth);
    }

    private void CollectHoisted(AstStatement stmt, int depth)
    {
        switch (stmt)
        {
            case AstLeaf { Ir: AssignStatement a } when depth > 0
                     && a.Target is RegisterExpr r:
                _hoisted.Add(RegisterName(r));
                break;

            case AstLeaf { Ir: IncrStatement i } when depth > 0
                     && i.Target is RegisterExpr target:
                _hoisted.Add(RegisterName(target));
                break;

            case AstBlock b:
                // A bare nested block is still its own scope in Haxe.
                CollectHoisted(b, depth + 1);
                break;

            case AstIf v:
                CollectHoisted(v.Then, depth + 1);
                if (v.Else is not null) CollectHoisted(v.Else, depth + 1);
                break;

            case AstWhile v:
                CollectHoisted(v.Body, depth + 1);
                break;

            case AstSwitch v:
                foreach (AstSwitchCase c in v.Cases) CollectHoisted(c.Body, depth + 1);
                break;

            case AstTry v:
                CollectHoisted(v.TryBody, depth + 1);
                CollectHoisted(v.Catch.Body, depth + 1);
                break;
        }
    }

    /// <summary>
    /// Hoists every register the body *reads before it writes*.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An accumulator compiles to a chain like <c>py = py + tmp3</c> repeated, and the
    /// structurer folds each step into the next. At the point it folds, the name has
    /// not been introduced yet, so the printer emits <c>var py = py + tmp3</c> - a
    /// declaration that reads itself, which Haxe reports as an unknown identifier
    /// because the <c>var</c> is not in scope until the statement ends.
    /// </para>
    /// <para>
    /// Declaring such a name at function scope fixes both halves at once. It is in
    /// scope for the read, and because the hoist registers the name before printing,
    /// the fold that follows prints <c>py = py + tmp3</c> - an assignment to the
    /// variable rather than a second, shadowing declaration of it. A pre-pass
    /// declaration that did not go through <c>_declared</c> gave only the first half
    /// and shadowed the variable with null, which is why the earlier attempt at this
    /// compiled and was wrong.
    /// </para>
    /// <para>
    /// Only names whose first appearance as a *read* precedes their first write are
    /// hoisted. A name written before it is read keeps its declaration where the
    /// bytecode put it.
    /// </para>
    /// </remarks>
    private void CollectReadBeforeWrite(AstBlock block)
    {
        var walk = new ReadBeforeWriteWalker(this);
        walk.VisitStmts(block.Statements);
        walk.Publish();
    }

    private sealed class ReadBeforeWriteWalker(HaxePrinter printer) : IrExprWalker
    {
        // The first occurrence of each name, and whether that occurrence was a read.
        private readonly Dictionary<string, bool> _first = new(StringComparer.Ordinal);

        public void VisitStmts(IEnumerable<AstStatement> stmts)
        {
            foreach (AstStatement s in stmts) VisitStmt(s);
        }

        private void Visit(AstBlock b) => VisitStmts(b.Statements);

        private void VisitStmt(AstStatement stmt)
        {
            switch (stmt)
            {
                case AstBlock b: Visit(b); break;
                case AstIf v: Visit(v.Then); if (v.Else is not null) Visit(v.Else); break;
                case AstWhile v: Visit(v.Condition); Visit(v.Body); break;
                case AstSwitch v:
                    Visit(v.Scrutinee);
                    foreach (AstSwitchCase c in v.Cases) Visit(c.Body);
                    break;
                case AstTry v: Visit(v.TryBody); Visit(v.Catch.Body); break;
                case AstLeaf { Ir: IrStatement ir }: Visit(ir); break;
                // Break, continue, goto, label and comments hold no expression that
                // can read a register.
                default: break;
            }
        }

        private void Visit(IrStatement ir)
        {
            switch (ir)
            {
                // The value is evaluated before the store, which is what makes
                // `py = py + tmp3` a read-before-write.
                case AssignStatement a:
                    Visit(a.Value);
                    VisitWrite(a.Target);
                    break;

                case IncrStatement i:
                    VisitWrite(i.Target);
                    break;

                case SetRefStatement r:
                    Visit(r.Value);
                    Visit(r.Target);
                    break;

                case FieldAssignStatement f:
                    Visit(f.Target); Visit(f.Value); break;
                case ThisFieldAssignStatement f:
                    Visit(f.Value); break;
                case DynFieldAssignStatement d:
                    Visit(d.Target); Visit(d.Value); break;
                case GlobalAssignStatement g:
                    Visit(g.Value); break;
                case MemorySetStatement m:
                    Visit(m.Target); Visit(m.Index); Visit(m.Value); break;
                case SetEnumFieldStatement e:
                    Visit(e.Target); Visit(e.Value); break;

                case ExprStatement e: Visit(e.Expr); break;
                case ReturnStatement r: Visit(r.Value); Visit(r.Discarded); break;
                case ThrowStatement t: Visit(t.Value); break;

                default: break;
            }
        }

        protected override void OnRead(RegisterExpr r) => Note(r, isRead: true);

        protected override void OnWrite(RegisterExpr r) => Note(r, isRead: false);

        private void Note(RegisterExpr r, bool isRead)
        {
            // The receiver is not a local. `RegisterName` prints register 0 as
            // `this`, and declaring it wrote `var this:Dynamic;` - which the parser
            // rejects outright, taking the whole file with it.
            if (r.Register == printer._options.ThisRegister) return;

            string name = printer.RegisterName(r);
            if (name.Length > 0 && !_first.ContainsKey(name))
                _first[name] = isRead;
        }

        /// <summary>Called once the walk is complete.</summary>
        public void Publish()
        {
            foreach ((string name, bool isRead) in _first)
            {
                // Nothing to do for a name already introduced - a parameter, or a
                // local the nested-block pass already hoisted. Declaring it again
                // would be a duplicate variable.
                if (!isRead || printer._declared.Contains(name)) continue;
                printer._hoisted.Add(name);
            }
        }
    }

    private void PrintBlock(AstBlock block, int depth, List<PrintedLine> sink)
    {
        foreach (var stmt in block.Statements)
            PrintStmt(stmt, depth, sink);
    }

    private void PrintStmt(AstStatement stmt, int depth, List<PrintedLine> sink)
    {
        switch (stmt)
        {
            case AstBlock b:
                PrintBlock(b, depth, sink);
                break;

            case AstLeaf leaf:
                PrintIr(leaf.Ir, depth, sink);
                break;

            case AstIf(var cond, var then, var els):
                // Both arms of the branch already reconverge at the merge point, so
                // the test decides nothing and both bodies are empty. Keeping it
                // would emit `if (x == null) { }`, which reads as a dropped check
                // rather than the no-op it is.
                if (then.Statements.Length == 0 && (els is null || els.Statements.Length == 0))
                {
                    sink.Add(new PrintedLine(Indent(depth) + $"// no-op branch on {RenderExpr(cond)}",
                        PrintedLineKind.Comment));
                    break;
                }

                // `if (c) { } else { s }` is `if (!c) { s }`. The empty arm is how
                // a null-coalesce comes out of the structurer - the condition
                // guards the value that is already there - and leaving it as two
                // arms makes every coalesce look like a dropped branch.
                if (then.Statements.Length == 0 && els is not null && els.Statements.Length > 0)
                {
                    sink.Add(new PrintedLine(Indent(depth)
                        + $"if (!({RenderExpr(cond)})) {{", PrintedLineKind.Code));
                    PrintBlock(els, depth + 1, sink);
                    sink.Add(new PrintedLine(Indent(depth) + "}", PrintedLineKind.Code));
                    break;
                }

                sink.Add(new PrintedLine(Indent(depth) + $"if ({RenderExpr(cond)}) {{", PrintedLineKind.Code));
                PrintBlock(then, depth + 1, sink);
                if (els is not null)
                {
                    sink.Add(new PrintedLine(Indent(depth) + "} else {", PrintedLineKind.Code));
                    PrintBlock(els, depth + 1, sink);
                }
                sink.Add(new PrintedLine(Indent(depth) + "}", PrintedLineKind.Code));
                break;

            case AstWhile(var cond, var body, var label):
                // Haxe has no labeled loop. The label names a `break`/`continue` target, so
                // dropping it is only safe where nothing targets it; where something
                // does, the target keeps its own name and the loop is marked.
                string prefix = label is null || Haxe ? "" : $"{label}: ";
                sink.Add(new PrintedLine(Indent(depth) + prefix + $"while ({RenderExpr(cond)}) {{", PrintedLineKind.Code));
                PrintBlock(body, depth + 1, sink);
                sink.Add(new PrintedLine(Indent(depth) + "}", PrintedLineKind.Code));
                break;

            case AstSwitch(var scrutinee, var cases):
                sink.Add(new PrintedLine(Indent(depth) + $"switch ({RenderExpr(scrutinee)}) {{", PrintedLineKind.Code));
                foreach (var c in cases)
                {
                    string caseLine = c.Value is int v ? $"case {v}:" : "default:";
                    sink.Add(new PrintedLine(Indent(depth + 1) + caseLine, PrintedLineKind.Code));

                    // Haxe scopes a case body to the braces, and without them the
                    // statements belong to no construct at all.
                    bool braced = c.Body.Statements.Length > 1
                        || c.Body.Statements.Any(x => x is AstIf or AstWhile or AstSwitch);

                    if (braced)
                    {
                        sink.Add(new PrintedLine(Indent(depth + 2) + "{", PrintedLineKind.Code));
                        PrintBlock(c.Body, depth + 3, sink);
                        sink.Add(new PrintedLine(Indent(depth + 2) + "}", PrintedLineKind.Code));
                    }
                    else
                    {
                        PrintBlock(c.Body, depth + 2, sink);
                    }
                }
                sink.Add(new PrintedLine(Indent(depth) + "}", PrintedLineKind.Code));
                break;

            case AstBreak(var label):
                sink.Add(new PrintedLine(Indent(depth) + Branch("break", label), PrintedLineKind.Code));
                break;

            case AstContinue(var label):
                sink.Add(new PrintedLine(Indent(depth) + Branch("continue", label), PrintedLineKind.Code));
                break;

            case AstGoto(var label):
                // Haxe has no goto, so a branch the structurer could not express is
                // recorded rather than written - emitted as code it is a parse error.
                sink.Add(new PrintedLine(Indent(depth) + (Haxe ? $"/* goto {label}; */" : $"goto {label};"),
                    Haxe ? PrintedLineKind.Comment : PrintedLineKind.Code));
                break;

            case AstLabel(var label):
                // Likewise a label: readable in a disassembly, unparseable in Haxe.
                sink.Add(new PrintedLine(Haxe ? $"/* {label}: */" : $"{label}:",
                    Haxe ? PrintedLineKind.Comment : PrintedLineKind.Label));
                break;

            case AstTry(var tryBody, var @catch):
                sink.Add(new PrintedLine(Indent(depth) + "try {", PrintedLineKind.Code));
                PrintBlock(tryBody, depth + 1, sink);
                sink.Add(new PrintedLine(Indent(depth) + $"}} catch ({RenderExpr(@catch.ExceptionRegister)}) {{", PrintedLineKind.Code));
                PrintBlock(@catch.Body, depth + 1, sink);
                sink.Add(new PrintedLine(Indent(depth) + "}", PrintedLineKind.Code));
                break;

            case AstComment(var text):
                sink.Add(new PrintedLine(Indent(depth) + "// " + text, PrintedLineKind.Comment));
                break;
        }
    }

    private void PrintIr(IrStatement ir, int depth, List<PrintedLine> sink)
    {
        if (ir is CommentStatement cs)
        {
            sink.Add(new PrintedLine(Indent(depth) + "// " + cs.Text, PrintedLineKind.Comment));
            return;
        }

        // The identifier is resolved here, because only the printer knows whether the
        // output declares locals and so whether this register prints as `tmp5` or `r5`.
        if (ir is NullCheckStatement nc)
        {
            sink.Add(new PrintedLine(
                Indent(depth) + $"// null check: {RegisterName(nc.Target)}", PrintedLineKind.Comment));
            return;
        }

        // A void tail call has to run before the return. Handled ahead of the switch
        // below because it is the one case that emits two lines.
        if (_pendingDeclaration is string pending)
        {
            _pendingDeclaration = null;
            sink.Add(new PrintedLine(
                Indent(depth) + $"var {pending} = 0;", PrintedLineKind.Code));
        }

        if (ir is ReturnStatement { Value: null, Discarded: not null } tail
            && tail.Discarded is not RegisterExpr)
        {
            sink.Add(new PrintedLine(Indent(depth) + RenderExpr(tail.Discarded) + ";", PrintedLineKind.Code));
            sink.Add(new PrintedLine(Indent(depth) + "return;", PrintedLineKind.Code));
            return;
        }

        string text = ir switch
        {
            AssignStatement s => Declare(s.Target, RenderExpr(s.Value)),
            ExprStatement s => $"{RenderExpr(s.Expr)};",
            FieldAssignStatement s => RenderMember(s.Target, s.FieldName) + $" = {RenderExpr(s.Value)};",
            ThisFieldAssignStatement s => UnresolvedMember(s.FieldName) is string m
                ? $"{RenderUnnamedReference(m)};"
                : $"this.{Member(s.FieldName)} = {RenderExpr(s.Value)};",
            DynFieldAssignStatement s => $"{RenderExpr(s.Target)}.{Member(s.FieldName)} = {RenderExpr(s.Value)};",
            GlobalAssignStatement s => $"{s.Name ?? $"g{s.GlobalIndex}"} = {RenderExpr(s.Value)};",
            MemorySetStatement s => $"{RenderExpr(s.Target)}[{RenderExpr(s.Index)}] = {RenderExpr(s.Value)};{MemComment(s.Kind)}",
            IncrStatement s => $"{EnsureDeclared(s.Target)}{(s.IsIncrement ? "++" : "--")};",
            SetEnumFieldStatement s => $"{RenderExpr(s.Target)}.field[{s.FieldSlot}] = {RenderExpr(s.Value)};",
            SetRefStatement s => $"{RenderExpr(s.Target)}.set({RenderExpr(s.Value)});",
            ReturnStatement { Value: null } => "return;",
            ReturnStatement s => $"return {RenderExpr(s.Value!)};",
            // A global nothing in the game's own code stores to holds whatever the loader
            // left there — for a reference type, null. Throwing one names a value that
            // cannot exist: `throw g1988` in an unimplemented callback reads as though
            // something meaningful were thrown. These are the abstract/interface stubs,
            // so the honest spelling is a throw of null with the slot kept for lookup.
            //
            // Scoped to `throw` on purpose. Applying it to every read replaced 65,622
            // sites tree-wide, dropped the slot's identity from all of them, and broke
            // two tests; the name is useful everywhere else.
            ThrowStatement { Value: GlobalAccessExpr g }
                when !_options.WrittenGlobals.Contains(g.GlobalIndex)
                    => $"throw null;  // global {g.GlobalIndex} ({g.Name}), never written: an unimplemented stub",

            ThrowStatement s => $"throw {RenderExpr(s.Value)};{(s.IsRethrow ? "  // rethrow" : "")}",
            _ => $"// {ir.GetType().Name}"
        };
        // Widths and signedness are noted once per statement, at the end of it.
        if (_notations.Count > 0)
            text += "  // " + string.Join(", ", _notations);

        _notations.Clear();

        sink.Add(new PrintedLine(Indent(depth) + text, PrintedLineKind.Code));
    }

    /// <summary>
    /// An assignment, prefixed with <c>var</c> the first time the name is introduced.
    /// Without this the emitted source refers to locals nothing declared.
    /// </summary>
    /// <summary>
    /// A register mutated in place (<c>++</c>, <c>--</c>) has to exist before it is
    /// touched; if nothing assigned it yet, declare it first.
    /// </summary>
    private string EnsureDeclared(RegisterExpr target)
    {
        string name = RegisterName(target);
        if (_declared.Add(name) && _options.DeclareLocals)
            _pendingDeclaration = name;
        return name;
    }

    private string? _pendingDeclaration;

    private string Declare(RegisterExpr target, string value)
    {
        string name = RegisterName(target);

        if (!_options.DeclareLocals || !_declared.Add(name))
            return $"{name} = {value};";

        return $"var {name} = {value};";
    }

    /// <summary>
    /// The identifier a register prints as. Debug info names most of them; a
    /// multi-use temporary with no name still needs one, and <c>r3</c> would not do
    /// once the body is declaring real variables.
    /// </summary>
    private string RegisterName(RegisterExpr r)
    {
        // A recovered name is a *variable*, never a member path. Debug info
        // sometimes records one that reads like a field access - `S.x` from an
        // inlined expression - and reducing it to an identifier is what keeps
        // `var S.x;` from being a parse error.
        if (r.Name is string name) return Member(name);
        if (r.Register == _options.ThisRegister) return "this";
        return _options.DeclareLocals ? "tmp" + r.Register : $"r{r.Register}";
    }

    private string RenderExpr(IrExpr expr) => expr switch
    {
            // Prefer the recovered source-level name; fall back to the register number for
    // registers the debug assigns table never named.
    RegisterExpr r => RegisterName(r),
        IntLiteral i => i.Value.ToString(),
        FloatLiteral f => f.Value.ToString("G"),
        BoolLiteral b => b.Value ? "true" : "false",
        StringLiteral s => $"\"{Escape(s.Value)}\"",
        NullLiteral => "null",
        BytesLiteral b => $"bytes[{b.BytesIndex}]",
        // A recovered expression nests, so operands need parenthesising by
        // precedence - without it `2 + r3 * r0` silently re-parses as `2 + (r3 * r0)`.
        BinaryExpr be => $"{Operand(be.Left, be.Op)} {BinaryOpText(be.Op)} " +
                         $"{Operand(be.Right, be.Op)}{UnsignedSuffix(be.Op)}",
        UnaryExpr { Op: UnaryOp.Neg } ue => $"-{RenderExpr(ue.Operand)}",
        UnaryExpr ue => $"!{RenderExpr(ue.Operand)}",
        FieldAccessExpr fa => RenderMember(fa.Target, fa.FieldName),
        ThisFieldAccessExpr tf => UnresolvedMember(tf.FieldName) is string m
            ? RenderUnnamedReference(m)
            : $"this.{Member(tf.FieldName)}",
        DynFieldAccessExpr df => $"{RenderExpr(df.Target)}.{Member(df.FieldName)}",
        // A global no type claims comes back from GlobalNames already spelled
        // `g<slot>` rather than null, so the name has to be inspected: the shape is
        // the only thing that distinguishes it from a real static's name.
        // A global nothing ever stores to holds whatever the runtime loader left in it —
        // for a reference type, null. `throw g1988` in an unimplemented callback is
        // therefore a `throw null` wearing a global's name, and reading it as a thrown
        // value is actively misleading: 574 sites, none of which could possibly throw
        // what the name suggests.
        GlobalAccessExpr g => Inlined(g) ?? (IsPlaceholderGlobal(g.Name)
            ? RecordUnresolvedGlobal(g.GlobalIndex)
            : g.Name),
        MemoryAccessExpr m => $"{RenderExpr(m.Target)}[{RenderExpr(m.Index)}]{MemComment(m.Kind)}",
        CallExpr c when AllocArrayCall(c) is string alloc => alloc,
        // A callee no type binds: call it by the name the emitter reserved a declaration
        // for, so the value is computed and the call survives recompilation.
        CallExpr c when NamedCall(c) is string named => $"{named}({string.Join(", ", c.Args.Select(RenderExpr))})",
        CallExpr c when UnresolvedCall(c.Callee) is string marker => $"{marker} null",
        CallExpr c => $"{RenderCallee(c.Callee)}({string.Join(", ", c.Args.Select(RenderExpr))})",
        ThisExpr => "this",
        // A function taken as a value. A method or static can be written as a
        // closure. An anonymous one is written inline as an arrow function, so it
        // reads where it is assigned; when no renderer is supplied it falls back
        // to a findex-derived name, which still keeps two closures distinct where
        // emitting `null` for both made them the same value.
        FuncRefExpr f => _options.HaxeSyntax && f.DisplayName.StartsWith("fn#")
            ? (_options.AnonymousFunctionLiteral?.Invoke(f) ?? UnnamedFunction(f))
            : Name(f.DisplayName),
        // A HashLink virtual type (structural type) cannot be instantiated with
        // <c>new</c> in Haxe. The bytecode's <c>New</c> on a virtual-type register
        // means "allocate an instance of this shape". In Haxe that is an object
        // literal with the shape's fields. Where the shape has no fields (an empty
        // structural type), an empty literal is valid.
        NewObjectExpr n => n.Type is VirtualType v
            // A shape's field names come from the bytecode and may collide with a
            // Haxe keyword - `class` is a field of a compiler AST shape.
            ? $"{{ {string.Join(", ", v.Fields.Select(f => $"{ModuleEmitter.Identifier(f.Name)}: null"))} }}"
            : New(n.Type),
        CastExpr { Kind: CastKind.ToDyn } c => $"({RenderExpr(c.Operand)} : Dynamic)",
        CastExpr { Kind: CastKind.ToSFloat } c => $"({RenderExpr(c.Operand)} : Float)",
        CastExpr { Kind: CastKind.ToUFloat } c => $"({RenderExpr(c.Operand)} : Float){Note("unsigned")}",
        CastExpr { Kind: CastKind.ToInt } c => $"Std.int({RenderExpr(c.Operand)})",
        // `cast(e, T)` is a runtime check that names the type, and Haxe rejects a T that
        // has type parameters - "Cast type parameters must be Dynamic". The unary
        // `cast e` is the same check without naming one, and the static type still
        // comes from where the value is used.
        CastExpr { Kind: CastKind.SafeCast } c => c.TargetType is null
            ? $"cast({RenderExpr(c.Operand)})"
            : ModuleEmitter.HaxeTypeName(c.TargetType) is var t && ModuleEmitter.IsGenericTypeText(t)
                ? $"cast({RenderExpr(c.Operand)})"
                : $"cast({RenderExpr(c.Operand)}, {t})",
        CastExpr { Kind: CastKind.UnsafeCast } c => $"cast {RenderExpr(c.Operand)}",
        CastExpr { Kind: CastKind.ToVirtual } c => $"cast {RenderExpr(c.Operand)}",
        CastExpr c => RenderExpr(c.Operand),
        // `null<T>` is a type, not a value: naming it where a value belongs is a parse
        // error. A runtime type value is `Type.typeof`, and a null value is `null`.
        TypeValueExpr { Type: ReferenceType { Kind: ReferenceKind.Null } } => "null",
        // The runtime type of a value, as a class reference. Rendering the type
        // expression instead would put `Array<Dynamic>` where Haxe wants `Array`,
        // which is a parse error.
        TypeValueExpr t => ModuleEmitter.ClassReference(t.Type),
        // `new T(args)`: a constructor reached through HashLink's static call form.
        // `new haxe.io.Bytes(b, len)` is the runtime's construction path, and its
        // constructor is private. The public `Bytes.alloc(length)` allocates zeroed
        // storage and cannot wrap an existing buffer, and the argument count keeps
        // the two apart, so the accessor is both accurate and necessary.
        NewExpr { TypeName: "haxe.io.Bytes", Args.Length: 2 } bytes =>
            $"@:privateAccess new haxe.io.Bytes("
            + $"{string.Join(", ", bytes.Args.Select(RenderExpr))})",

        // `hl.types.ArrayObj`'s constructor takes no arguments. The capacity hint the
        // bytecode passes is an allocation optimisation with no Haxe spelling, so
        // the argument is dropped rather than carried into a call that rejects it -
        // 1,535 sites of "Too many arguments".
        //
        // Deliberately emitted without a trailing note: the statement's `;` is added
        // by the caller *after* this string, so anything written here lands inside
        // the comment and swallows the terminator. A first attempt did exactly that
        // and put "Missing ;" at 3,283 sites - a new error class manufactured by a
        // comment that was meant to be helpful.
        NewExpr { TypeName: "hl.types.ArrayObj" or "hl.types.ArrayDyn" } bare =>
            "new " + bare.TypeName + "()",

        NewExpr n => n.Args.Length == 0
            ? $"new {n.TypeName}()"
            : $"new {n.TypeName}({string.Join(", ", n.Args.Select(RenderExpr))})",
        TypeOfExpr t => $"Type.typeof({RenderExpr(t.Operand)})",
        ArrayLengthExpr a => $"{RenderExpr(a.Operand)}.length",
// A `ref<T>` in the bytecode is an out-parameter: Haxe compiles one by passing
        // the value and the compiler materialises the cell itself, so `hl.Ref` is
        // never named in Haxe source. Passing the operand straight through undoes
        // the artifact; writing `new Ref(...)` is both unconstructible in Haxe and
        // a type mismatch wherever the parameter is really a `T`.
        RefExpr r => RenderExpr(r.Operand),
        DerefExpr d => $"{RenderExpr(d.Operand)}.get()",
        EnumAllocExpr e => New(e.EnumType),
        EnumIndexExpr e => $"{RenderExpr(e.Operand)}.getIndex()",
        // `e as T` and `cast(e, T)` are the same runtime check in Haxe, but the `as`
            // operator does not parse in every toolchain this output has to satisfy,
            // so the form that always compiles is preferred.
            EnumFieldExpr e => Haxe
                ? $"cast({RenderExpr(e.Operand)}, {e.CtorName}).{e.FieldName}"
                : $"({RenderExpr(e.Operand)} as {e.CtorName}).{e.FieldName}",
        MakeEnumExpr m => $"{m.CtorName}({string.Join(", ", m.Args.Select(RenderExpr))})",
        StdStringifyExpr x => $"Std.string({RenderExpr(x.Value)})",
        // A static call that carried its receiver as the first argument, turned back
        // into the instance call the source wrote.
        ReceiverCallExpr rc => rc.Args.Length == 0
            ? $"{RenderExpr(rc.Receiver)}.{Member(rc.Method)}"
            : $"{RenderExpr(rc.Receiver)}.{Member(rc.Method)}"
              + $"({string.Join(", ", rc.Args.Select(RenderExpr))})",

        // A private member, reached with the accessor that makes it legal.
        PrivateAccessExpr pa =>
            $"@:privateAccess {pa.Path}({string.Join(", ", pa.Args.Select(RenderExpr))})",
        RawExpr r => r.Text,
        _ => "?"
    };

    // Renders an operand of `parent`, parenthesising when the operand binds looser.
    private string Operand(IrExpr expr, BinaryOp parent)
    {
        if (expr is not BinaryExpr inner) return RenderExpr(expr);
        return Precedence(inner.Op) < Precedence(parent)
            ? $"({RenderExpr(inner)})"
            : RenderExpr(expr);
    }

    // Haxe/JavaScript binding strength: * / % shifts bind tightest, then + -, then
    // comparison, then & ^ |.
    private static int Precedence(BinaryOp op) => op switch
    {
        BinaryOp.Mul or BinaryOp.SDiv or BinaryOp.UDiv or BinaryOp.SMod or BinaryOp.UMod
            or BinaryOp.Shl or BinaryOp.SShr or BinaryOp.UShr => 5,

        BinaryOp.Add or BinaryOp.Sub => 4,

        BinaryOp.Lt or BinaryOp.Lte or BinaryOp.Gt or BinaryOp.Gte or BinaryOp.ULt or BinaryOp.UGte
            or BinaryOp.Eq or BinaryOp.NotEq => 3,

        BinaryOp.And => 2,
        BinaryOp.Xor => 1,
        BinaryOp.Or => 0,
        _ => 4,
    };

    /// <summary>
    /// A name to call instead of the unresolved marker, or null to keep the marker.
    /// </summary>
    /// <remarks>
    /// Only a static callee with no recovered name qualifies, and only in Haxe
    /// output. Whether a declaration can actually be written for it — it must not
    /// read <c>this</c> — is the renderer's decision, and it answers null there.
    /// </remarks>
    private string? NamedCall(CallExpr c)
    {
        if (!Haxe) return null;
        if (c.Callee is not StaticFuncRef { DisplayName: var dn } r) return null;
        if (!dn.StartsWith("fn#", StringComparison.Ordinal)) return null;

        return _options.UnresolvedCallName?.Invoke(r.FIndex);
    }

    /// <summary>
    /// A marker for a call that has no Haxe callee, or null when there is one.
    /// <para>
    /// The findex is a native with no Haxe equivalent. Rendering the callee as
    /// <c>null</c> and letting the call append its arguments produces
    /// <c>null(x, y)</c> - a call on a literal. The whole call is marked instead.
    /// </para>
    /// </summary>
    private string? UnresolvedCall(CalleeRef callee) => callee switch
    {
        StaticFuncRef s when Haxe && s.DisplayName.StartsWith("fn#")
            => $"/* unresolved call {s.DisplayName} */",
        _ => null,
    };

    /// <summary>
    /// A marker for a member reference the bytecode could not name, or null when the
    /// name is real. A closure lowered through an unnamed proto arrives carrying
    /// <c>fn#N</c> or <c>proto[N]</c>; sanitizing that would invent a member name
    /// that resolves to nothing, which reads as a working call site.
    /// </summary>
    /// <summary>
    /// The name given to an anonymous function, derived from its findex so that it
    /// is stable across runs and distinct from every other. The findex is recorded
    /// so the emitter can declare a stub carrying the signature the bytecode has.
    /// </summary>
    /// <summary>Records an unlinked global and returns the name it prints as.</summary>
    /// <summary>Whether a global name is the synthesised placeholder rather than a real one.</summary>
    private static bool IsPlaceholderGlobal(string? name)
    {
        if (string.IsNullOrEmpty(name) || name[0] != 'g') return true;

        for (int i = 1; i < name.Length; i++)
            if (!char.IsAsciiDigit(name[i])) return false;

        return true;
    }

    /// <summary>Records an unlinked global and returns the name it prints as.</summary>
    private string RecordUnresolvedGlobal(int slot)
    {
        _unresolvedGlobals.Add(slot);
        return $"g{slot}";
    }

    private static string UnnamedFunction(int findex) =>
        ModuleEmitter.AnonymousFunctionName(findex);

    private string UnnamedFunction(FuncRefExpr f) => UnnamedFunction(f.FIndex);

    private string? UnresolvedMember(string fieldName) =>
        fieldName.StartsWith("fn#", StringComparison.Ordinal) ? fieldName
        : fieldName.StartsWith("proto[", StringComparison.Ordinal) ? fieldName
        : null;

    /// <summary>
    /// Renders a reference to a function the bytecode does not name.
    /// <para>
    /// A member reference can land here too: a closure lowered through a proto slot
    /// out of range keeps the findex name. The findex is in the name, so it is
    /// recorded and named exactly like a bare reference - the emitter declares one
    /// stub either way, and leaving these as <c>null</c> would make the same closure
    /// a name in one place and a null in another.
    /// </para>
    /// </summary>
    private string RenderUnnamedReference(string displayName) =>
        TryFindexOf(displayName) is int findex ? UnnamedFunction(findex)
            : $"/* unresolved {displayName} */ null";

    /// <summary>The findex in a <c>fn#N (...)</c> name, or null when there is none.</summary>
    private static int? TryFindexOf(string displayName)
    {
        if (!displayName.StartsWith("fn#", StringComparison.Ordinal)) return null;

        int end = displayName.IndexOfAny([' ', '(', ':']);
        if (end < 0) end = displayName.Length;
        return int.TryParse(displayName[3..end], out int findex) ? findex : null;
    }

    private string RenderMember(IrExpr target, string fieldName) =>
        UnresolvedMember(fieldName) is string marker ? RenderUnnamedReference(marker)
            : $"{Inlined(target) ?? RenderExpr(target)}.{Member(fieldName)}";

    /// <summary>
    /// The text to print for a global holding a value the source never named as a
    /// variable - a class reference or a string literal.
    /// </summary>
    /// <remarks>
    /// Reading <c>Data.root</c> out of the bytecode arrives as a field access whose
    /// receiver is a global holding the <c>Data</c> class object; printing that
    /// receiver as <c>g1273</c> both invents a variable and hides the fact that the
    /// source said <c>Data</c>. A string constant is the same shape without the
    /// member access.
    /// </remarks>
    private string? Inlined(IrExpr target) =>
        target is GlobalAccessExpr { Name: not null } g
        && _options.InlinedGlobals.TryGetValue(g.GlobalIndex, out string? text)
            ? text
            : null;

    /// <summary>
    /// An allocation. <c>Dynamic</c>, <c>Void</c> and an unresolved type have no
    /// constructor to call - Haxe rejects <c>new Dynamic()</c> outright - so the
    /// allocation they stand for is written as the empty structure literal, which
    /// is a real value and keeps the statement well-typed.
    /// </summary>
    private static string New(HlType type)
    {
        string t = ModuleEmitter.HaxeTypeName(type);
        return t is "Dynamic" or "Void" or "?" ? "{}" : $"new {t}()";
    }

    /// <summary>
    /// <c>std.alloc_array(T, n)</c> rewritten as an array literal of the right
    /// length, or null when this is some other call.
    /// <para>
    /// HashLink allocates a raw, uninitialised array; Haxe has no equivalent, and
    /// <c>Std.alloc_array</c> does not exist there. A comprehension of the right
    /// length is as close as Haxe source can say and, unlike the name it replaces,
    /// it compiles.
    /// </para>
    /// </summary>
    private string? AllocArrayCall(CallExpr c)
    {
        if (c.Callee is not StaticFuncRef { DisplayName: "std.alloc_array" }) return null;
        if (c.Args.Length < 2) return null;

        string length = RenderExpr(c.Args[1]);
        bool primitive = c.Args[0] is TypeValueExpr t
            && ModuleEmitter.HaxeTypeName(t.Type) is "Int" or "Float" or "Bool";

        return primitive
            ? $"[for (i in 0...{length}) cast {RenderExpr(c.Args[0])}]"
            : $"[for (i in 0...{length}) null]";
    }

    private string RenderCallee(CalleeRef callee) => callee switch
    {
        // An unnamed findex is a native with no Haxe equivalent. Naming it keeps the
        // output parseable and says plainly that the call is unresolved.
        StaticFuncRef s when _options.HaxeSyntax && s.DisplayName.StartsWith("fn#") =>
            $"/* unresolved {s.DisplayName} */ null",

        StaticFuncRef s => Name(s.DisplayName),
        // An unresolved proto arrives as `fn#N (file:line)`, which is not a member
        // name. The receiver still is, so the call is kept and marked.
        MethodRef m when _options.HaxeSyntax && m.DisplayName.StartsWith("fn#")
            => $"{RenderExpr(m.Receiver)}/* {m.DisplayName} */",

        MethodRef m => $"{RenderExpr(m.Receiver)}.{Name(m.DisplayName)}",
        ClosureCallRef c => RenderExpr(c.ClosureExpr),
        _ => "?"
    };

    /// <summary>One expression as text, for tests and tooling.</summary>
    public string Render(IrExpr expr)
    {
        string text = RenderExpr(expr);

        if (_notations.Count == 0) return text;

        string notes = string.Join(", ", _notations);
        _notations.Clear();
        return $"{text}  // {notes}";
    }

    /// <summary>Whether output is Haxe source rather than a disassembly.</summary>
    private bool Haxe => _options.HaxeSyntax;

    /// <summary>
    /// A <c>break</c> or <c>continue</c>. Haxe has no labeled one and the loop that
    /// carried the label has no label to emit, so the branch is written unlabeled
    /// and the target it lost is recorded beside it - an unlabeled <c>break</c> in a
    /// nested loop leaves the wrong one, and that has to be visible in the output
    /// rather than inferred.
    /// </summary>
    private string Branch(string keyword, string? label) =>
        label is null || !Haxe
            ? (label is null ? $"{keyword};" : $"{keyword} {label};")
            : $"{keyword}; // lost label {label}";

    /// <summary>A function name, spelled the way the current mode expects.</summary>
    private string Name(string displayName)
    {
        if (!_options.HaxeSyntax) return displayName;

        // `@:privateAccess` is metadata this printer attached to make a private call
        // legal, not part of the name. Running it through the sanitiser would mangle
        // the `@` into an underscore and quietly turn the fix back into a parse
        // error, so it is held aside and reapplied to the sanitised path.
        const string Accessor = "@:privateAccess ";
        bool accessor = displayName.StartsWith(Accessor, StringComparison.Ordinal);
        string bare = accessor ? displayName[Accessor.Length..] : displayName;

        // An unresolved findex is named with its debug location - useful when reading
        // a disassembly, but a source location is not part of an identifier. The
        // same reduction applies to a member name reached through a closure, which
        // arrives carrying that location too.
        string path = ModuleEmitter.MemberPath(bare.Replace("::", "."));
        return accessor ? Accessor + path : path;
    }

    /// <summary>A member name reduced to something the parser accepts.</summary>
    private string Member(string fieldName) =>
        _options.HaxeSyntax ? ModuleEmitter.Identifier(fieldName) : fieldName;

    private static string BinaryOpText(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+", BinaryOp.Sub => "-", BinaryOp.Mul => "*",
        BinaryOp.SDiv or BinaryOp.UDiv => "/",
        BinaryOp.SMod or BinaryOp.UMod => "%",
        BinaryOp.Shl => "<<", BinaryOp.SShr => ">>", BinaryOp.UShr => ">>>",
        BinaryOp.And => "&", BinaryOp.Or => "|", BinaryOp.Xor => "^",
        BinaryOp.Lt or BinaryOp.ULt => "<", BinaryOp.Lte => "<=",
        BinaryOp.Gt => ">", BinaryOp.Gte or BinaryOp.UGte => ">=",
        BinaryOp.Eq => "==", BinaryOp.NotEq => "!=",
        _ => "?"
    };

    // Widths and signedness the bytecode carries but Haxe has no type for. They go
    // at the end of the statement: written inline they land inside an `if (...)` and
    // comment out the closing paren, which is not parseable.
    private readonly List<string> _notations = [];

    /// <summary>Records a width or signedness to note on the current statement.</summary>
    private string Note(string notation)
    {
        if (!_notations.Contains(notation)) _notations.Add(notation);
        return "";
    }

    private string UnsignedSuffix(BinaryOp op)
    {
        if (op is BinaryOp.UDiv or BinaryOp.UMod or BinaryOp.UShr or BinaryOp.ULt or BinaryOp.UGte)
            return Note("unsigned");
        return "";
    }

    private string MemComment(MemoryKind k)
    {
        if (k == MemoryKind.I8) return Note("i8");
        if (k == MemoryKind.I16) return Note("i16");
        return "";
    }

    private static string Indent(int depth) => new(' ', depth * 4);

    private static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
}
