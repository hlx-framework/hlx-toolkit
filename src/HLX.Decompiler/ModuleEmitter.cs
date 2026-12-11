using System.Text;
using HLX.Core.Analysis;

namespace HLX.Decompiler;

/// <summary>Controls what <see cref="ModuleEmitter"/> writes out.</summary>
public sealed record EmitOptions
{
    /// <summary>
    /// Packages not emitted: Haxe's own standard library is already available to a
    /// generated module, and redeclaring it would collide. The bytecode carries
    /// thousands of std types that must not be regenerated.
    /// </summary>
    public IReadOnlySet<string> SkipPackages { get; init; } = DefaultSkipPackages;

    /// <summary>Skip root-package types Haxe already declares. On by default.</summary>
    public bool SkipStandardLibrary { get; init; } = true;

    /// <summary>
    /// Worker threads to emit with. 0 or 1 emits in order on the calling thread; above
    /// that, types are spread across workers and arrive as they finish. The win is
    /// real but bounded - on a module this size emission is roughly a third of the
    /// wall time and the rest is the caller's file writes.
    /// </summary>
    public int Parallelism { get; init; }

    /// <summary>
    /// Standard library types that live in the root package, where a package filter
    /// cannot reach them - <c>String</c> has no <c>haxe.</c> prefix to match on.
    /// Haxe declares all of these itself, and the bytecode carries a copy of each:
    /// in the game module that is 1,164 separate declarations of the same
    /// <c>String</c> class, which would all collide on one output path.
    /// </summary>
    public static readonly IReadOnlySet<string> StandardLibraryRoots =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "String", "Array", "Date", "DateTools", "Bytes", "Dynamic", "Ereg",
            "Error", "Lambda", "Math", "Reflect", "Single", "Std", "StringBuf",
            "StringTools", "Sys", "Trace", "Type", "Xml", "Random", "hl",
        };

    /// <summary>Whether Haxe itself declares this type, and so it must not be redeclared.</summary>
    /// <remarks>
    /// Case-insensitive, because HashLink spells these inconsistently - the game
    /// module carries both <c>EReg</c> and the <c>ereg</c> abstract. Matching only
    /// one casing lets the other through, and the two then collide on a
    /// case-insensitive filesystem even though their paths differ as strings.
    /// </remarks>
    public static bool IsStandardLibrary(string qualifiedName) =>
        !qualifiedName.Contains('.') && StandardLibraryRoots.Contains(qualifiedName);

    /// <summary>Emit method bodies as well as signatures.</summary>
    public bool Bodies { get; init; } = true;

    /// <summary>Restrict output to one package (and its subpackages), or null for all.</summary>
    public string? PackageFilter { get; init; }

    public static readonly IReadOnlySet<string> DefaultSkipPackages =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "haxe", "hl", "sys", "std", "python", "lua", "js", "neko", "cpp", "java",
            "cs", "php", "flash", "eval", "utest", "format", "hxp",
        };

}

/// <summary>
/// Writes a parsed module back out as Haxe source.
/// </summary>
/// <remarks>
/// <para>
/// This reconstructs <em>declarations</em>: packages, classes, fields, methods and
/// enums, with bodies from the same lowering pipeline the viewer uses. It is the
/// substrate the recompile milestone needs - without declarations there is nothing
/// for method bodies to live in.
/// </para>
/// <para>
/// Two orderings are load-bearing and preserved exactly, because the rest of the
/// toolkit depends on them:
/// </para>
/// <list type="bullet">
/// <item>fields and methods in table order, so their slots stay what the bytecode
/// said they are - the generated gamelib addresses fields by index;</item>
/// <item>enum constructors in table order, so <c>EnumIndex</c> still yields the
/// value the bytecode compares against.</item>
/// </list>
/// <para>
/// Known limits: Haxe has no <c>goto</c>, so a function whose control flow could not
/// be structured is emitted as a comment rather than as broken source; inline
/// <c>asm</c> is dropped; and monomorphised generic types come out already
/// specialised, with no type parameters to bind.
/// </para>
/// </remarks>
public static class ModuleEmitter
{
    // HlFunction.FunctionIndex is a unified findex shared with natives and NOT an
    // array position, so protos and bindings must be resolved through this rather
    // than by indexing Functions directly.
    private static Dictionary<int, HlFunction> Index(HlModule module)
    {
        var map = new Dictionary<int, HlFunction>(module.Functions.Length);
        foreach (HlFunction f in module.Functions) map.TryAdd(f.FunctionIndex, f);
        return map;
    }

    /// <summary>
    /// Per-module work shared across every emitted declaration. Building these once
    /// matters: each is O(module), and doing it per type or per method turned a
    /// single-package emit of a 48k-function module into minutes of rebuild.
    /// </summary>
    private sealed class Context(HlModule module)
    {
        public HlModule Module { get; } = module;
        public Core.Analysis.ModuleNames Names { get; } = new(module);
        public GlobalNames Globals { get; } = Analysis.GlobalNames.Build(module);
        public Dictionary<int, HlFunction> Functions { get; } = Index(module);

        /// <summary>
        /// Global slots some function stores to, anywhere in the module.
        /// </summary>
        /// <remarks>
        /// A slot nothing writes holds whatever the runtime loader left in it, which
        /// for a reference type is null. Reading such a slot is therefore a read of
        /// null, and rendering it as the global's own name misleads: 574 sites read
        /// <c>throw g1988</c> where the only possible value is null.
        /// </remarks>
        public HashSet<int> WrittenGlobals { get; } = WrittenGlobalsIn(module);

        /// <summary>
        /// Global slots the module's init function gives a value to.
        /// </summary>
        /// <remarks>
        /// Haxe compiles every module-level <c>var</c> into a global slot and
        /// initialises it from a synthetic entry-point function - <c>fun$init</c>,
        /// foundex 48663 here, 1,694 stores in 124,031 instructions. The values are in
        /// the bytecode; they are class references built by <c>Type::initClass</c> and
        /// enum constants read out of constant arrays, so recovering them means
        /// constant-evaluating that function. Not done yet, and the declaration says so
        /// rather than pretending the value is missing.
        /// </remarks>
        public HashSet<int> InitialisedGlobals { get; } = InitSlots(module);

        /// <summary>
        /// Global slots the init function actually writes, by instruction.
        /// </summary>
        /// <remarks>
        /// Kept apart from <see cref="InitialisedGlobals"/> because the two need to be
        /// told apart in the emitted comment: a slot in both had its value followed
        /// through a store, and a slot only in this one is named by the module's
        /// constant table. Reporting the table's values as coming from the init
        /// function sends a reader looking for a store that is not there.
        /// </remarks>
        public HashSet<int> InitStores { get; } = InitStoreSlots(module);

        /// <summary>
        /// Findexes that need a named declaration emitted alongside the types.
        /// </summary>
        /// <remarks>
        /// A call to a function no type binds — the stdlib helpers the Haxe compiler
        /// emits without binding them anywhere — has no name to call. Substituting
        /// <c>null</c> for the result discarded a value the bytecode had already
        /// computed, at 9,068 sites.
        /// <para>
        /// Writing the body inline is not the fix either. The original bytecode calls
        /// one shared helper; recompiling a body pasted at each of 8,836 call sites
        /// produces a module with 8,836 copies of it and no call — a different program.
        /// A named declaration with the body keeps the call, so the shape survives the
        /// round trip.
        /// </para>
        /// <para>
        /// Concurrent: emission is parallel and one Context is shared by every worker.
        /// </para>
        /// </remarks>
        public System.Collections.Concurrent.ConcurrentDictionary<int, byte> NamedHelpers { get; } = new();

        /// <summary>
        /// Slots that are not really variables - class references and string
        /// constants - so a read of one prints the expression the source wrote.
        /// </summary>
        /// <remarks>
        /// Built once per module rather than per function: it walks every global
        /// slot, and <c>EmitBody</c> runs once per function body in a module with
        /// tens of thousands of them.
        /// </remarks>
        public IReadOnlyDictionary<int, string> InlinedGlobals { get; }
            = InlinedGlobalsIn(module);

        /// <summary>
        /// Slots holding a class reference, so a member access through one names the
        /// class rather than a variable.
        /// </summary>

        /// <summary>Values recovered from that init function, by global slot.</summary>
        /// <remarks>
        /// Built lazily: a <c>Context</c> is also constructed for stub modules during
        /// indexing, and those have no init function to walk. Eager construction threw
        /// on the first of them and lost the whole emit.
        /// </remarks>
        public Analysis.GlobalInitialisers? Initialisers { get; } = BuildInitialisers(module);

        private static Analysis.GlobalInitialisers? BuildInitialisers(HlModule module)
        {
            HlFunction? init = null;
            foreach (HlFunction f in module.Functions)
                if (f.FunctionIndex == module.EntryPoint) { init = f; break; }

            return init is null ? null : Analysis.GlobalInitialisers.Build(module);
        }

        private static HashSet<int> WrittenGlobalsIn(HlModule module)
        {
            // Only functions a type actually reaches count. HashLink runs a synthetic
            // globals-init at module load that stores a default into every slot, so
            // counting it would make *every* global look written and the whole test
            // vacuous. That function belongs to no type and is never emitted, which is
            // exactly why a store there says nothing about the game's own code.
            var reachable = new HashSet<int>();
            foreach (HlType t in module.Types)
            {
                if (t is not ObjectType o) continue;
                foreach (HlProto p in o.Protos) reachable.Add(p.FunctionIndex);
                foreach (HlBinding b in o.Bindings) reachable.Add(b.FunctionIndex);
            }

            var written = new HashSet<int>();
            foreach (HlFunction fn in module.Functions)
            {
                if (!reachable.Contains(fn.FunctionIndex)) continue;
                foreach (HlInstruction ins in fn.Instructions)
                    if (ins.Opcode == HlOpcode.SetGlobal && ins.Operands.Length > 0)
                        written.Add(ins.Operands[0]);
            }

            return written;
        }
    }

    public const string Header =
        "// Generated by HLX.Decompiler from HashLink bytecode.\n" +
        "// Field, method and enum-constructor order is significant: it mirrors the\n" +
        "// bytecode's slot and index tables.\n";

    /// <summary>
    /// Emits every non-skipped type, keyed by output path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Streamed rather than buffered. A whole 47k-type module is tens of megabytes
    /// of source; collecting it all before returning is what exhausted memory, and
    /// sorting it bought nothing the caller wanted.
    /// </para>
    /// <para>
    /// With <see cref="EmitOptions.Parallelism"/> above one the work is spread over
    /// worker tasks and results arrive out of order. Nothing observable depends on
    /// that ordering - each entry is an independent file - and the consumer's own
    /// writing overlaps the remaining emission rather than waiting for it.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The globals that are not really variables, for callers outside the emitter.
    /// </summary>
    internal static IReadOnlyDictionary<int, string> InlinedGlobalsFor(HlModule module) =>
        InlinedGlobalsIn(module);

    /// <summary>A Haxe string literal, quoted and escaped.</summary>
    internal static string StringLiteral(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"")
              .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"";

    private static HashSet<int> InitSlots(HlModule module)
        {
            var slots = InitStoreSlots(module);

            // A slot the module's constant table names is initialised too, even
            // though no instruction writes it - the value is in the table. Leaving
            // these out reported 24,170 string constants as "never initialised, so
            // null at runtime", which is both the wrong comment and the reason
            // `Const.WORLD_LEVEL_NAME` came out undeclared.
            foreach (HlConstant c in module.Constants)
                if ((uint)c.GlobalIndex < (uint)module.Globals.Length)
                    slots.Add(c.GlobalIndex);

            return slots;
        }

    /// <summary>
    /// Slots holding a class reference, mapped to the class's Haxe name.
    /// </summary>
    /// <remarks>
    /// Only a companion type qualifies. <c>$Data</c> names a class's statics and
    /// <c>h3d.$Engine</c> the companion of <c>h3d.Engine</c>; a global of that type
    /// that nothing writes can only be the class object, which is the name the
    /// source wrote when it said <c>Data.root</c>.
    /// <para>
    /// A slot also named by the constant table is left out: that table's word for
    /// what a slot holds beats an inference from its type, and the two never
    /// overlap in practice anyway - the table's slots are all strings.
    /// </para>
    /// </remarks>
    private static void ClassValuedGlobalsIn(
        HlModule module, Dictionary<int, string> map, HashSet<int> stored)
    {
        for (int slot = 0; slot < module.Globals.Length; slot++)
        {
            if (stored.Contains(slot)) continue;
            if ((uint)module.Globals[slot] >= (uint)module.Types.Length) continue;

            if (module.Types[module.Globals[slot]] is not ObjectType { Name: { Length: > 0 } name })
                continue;
            if (Core.Analysis.ModuleNames.ClassNameOf(name) is not { } cls) continue;

            map.TryAdd(slot, cls);
        }
    }

        /// <summary>The slots <c>fun$init</c> stores to, i.e. the globals with a real value.</summary>
        /// <summary>
    /// Global slots that are not really variables, mapped to the text to print at
    /// their use site.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Haxe caches a class object in a module global and reads statics through it,
    /// so <c>Data.root</c> compiles to a field access whose receiver is a global.
    /// Nothing ever stores that global - the class object is not a value the source
    /// named - which left the emit writing <c>g1273.root</c> and declaring
    /// <c>public static var g1273:Data;</c> with "never initialised" beside it. The
    /// global's declared type is the companion <c>$Data</c>, and that is exactly the
    /// class the source referred to.
    /// </para>
    /// <para>
    /// The module's constant table does the same for string constants, 24,170 of
    /// them, so <c>"Invalid constant value: "</c> came back as a slot named
    /// <c>g1282</c> rather than as the literal the source wrote.
    /// </para>
    /// <para>
    /// Restricted to slots nothing writes. A global that <em>is</em> stored holds a
    /// value the game's own code put there, and substituting an expression for it
    /// would silently change behaviour.
    /// </para>
    /// </remarks>
    private static IReadOnlyDictionary<int, string> InlinedGlobalsIn(HlModule module)
    {
        var stored = InitStoreSlots(module);
        var map = new Dictionary<int, string>();

        // String constants, from the module's own table rather than an instruction.
        foreach (HlConstant c in module.Constants)
        {
            if (stored.Contains(c.GlobalIndex)) continue;
            if (c.FieldTypes.Length == 0) continue;
            if ((uint)c.GlobalIndex >= (uint)module.Globals.Length) continue;
            if ((uint)module.Globals[c.GlobalIndex] >= (uint)module.Types.Length) continue;

            // `String` is an object type in the table, not the `string` primitive.
            if (module.Types[module.Globals[c.GlobalIndex]] is not ObjectType { Name: "String" })
                continue;

            int textIndex = c.FieldTypes[0];
            if ((uint)textIndex >= (uint)module.Strings.Length) continue;

            map[c.GlobalIndex] = StringLiteral(module.Strings[textIndex]);
        }

        ClassValuedGlobalsIn(module, map, stored);
        return map;
    }

        private static HashSet<int> InitStoreSlots(HlModule module)
        {
            // `EntryPoint` is a findex, not a position in the function list. Indexing
            // with it picks a different function, which is how this reported "never
            // initialised" for every slot `fun$init` actually fills.
            HlFunction? init = null;
            foreach (HlFunction f in module.Functions)
                if (f.FunctionIndex == module.EntryPoint) { init = f; break; }

            if (init is null) return [];

            var slots = new HashSet<int>();
            foreach (HlInstruction ins in init.Instructions)
                if (ins.Opcode == HlOpcode.SetGlobal && ins.Operands.Length > 0)
                    slots.Add(ins.Operands[0]);

            return slots;
        }

    public static IEnumerable<(string Path, string Source)> EmitAll(HlModule module, EmitOptions? options = null)
    {
        EmitOptions opts = options ?? new EmitOptions();

        // One Context for the whole module, created here rather than inside each
        // path: the named-helper declarations can only be written once every type
        // has been emitted and reported which helpers it needed.
        var context = new Context(module);

        return WithNamedHelpers(module, opts, context,
            opts.Parallelism <= 1
                ? EmitSequential(module, opts, context)
                : EmitParallel(module, opts, context));
    }

    /// <summary>
    /// Measures how much of each function's bytecode reached the emitted source.
    /// </summary>
    /// <remarks>
    /// Not a correctness proof — see <see cref="FunctionFidelity"/> — but it is the
    /// only measure that sees a value being thrown away, because everything thrown
    /// away still compiles.
    /// </remarks>
    public static IReadOnlyList<FunctionFidelity> MeasureFidelity(HlModule module)
    {
        var mn = new Core.Analysis.ModuleNames(module);
        var report = new List<FunctionFidelity>();

        foreach (HlFunction fn in module.Functions)
        {
            if (fn.Instructions.IsEmpty) continue;

            // Structured through the same path the emitter uses, so the measurement
            // cannot pass on a tree the emitter does not actually produce.
            ControlFlowGraph cfg = GraphBuilder.Build(fn);
            DominatorTree doms = DominatorTree.Compute(cfg);
            PostDominatorTree pdoms = PostDominatorTree.Compute(cfg);
            LoopForest loops = LoopForest.Build(cfg, doms);

            var lowering = new IrLowering(fn, module, mn.FunctionNames);
            AstBlock ast = AstTidy.Simplify(
                AstBuilder.StructureFunction(cfg, doms, pdoms, loops, lowering,
                    out ImmutableArray<int> unvisited));

            var printer = new HaxePrinter(new PrintOptions { HaxeSyntax = true, DeclareLocals = true });

            report.Add(new FunctionFidelity
            {
                FunctionIndex = fn.FunctionIndex,
                Name = mn.FunctionNames.GetValueOrDefault(fn.FunctionIndex, $"fn#{fn.FunctionIndex}"),
                Instructions = fn.Instructions.Length,
                Emitted = lowering.Emitted,
                Fused = lowering.Fused,
                Structural = lowering.Structural,
                LostCount = lowering.Lost,
                UnvisitedRegions = unvisited.Length,
                LiveUnvisited = CountEntryReachable(cfg, unvisited),
                PrintedLines = printer.PrintTo(ast).Count(l => l.Kind == PrintedLineKind.Code),
            });
        }

        return report;
    }

    /// <summary>
    /// How many missed blocks the function's entry can still get to.
    /// </summary>
    /// <remarks>
    /// Plain graph reachability from the entry, then intersected with the blocks the
    /// structurer missed. A missed block with no path from the entry is dead whatever
    /// the printer does with it.
    /// </remarks>
    private static int CountEntryReachable(ControlFlowGraph cfg, ImmutableArray<int> missed)
    {
        if (missed.IsEmpty) return 0;

        var missedSet = missed.ToHashSet();
        var seen = new HashSet<int> { cfg.EntryBlockId };
        var queue = new Queue<int>();
        queue.Enqueue(cfg.EntryBlockId);

        int live = 0;
        while (queue.Count > 0)
        {
            foreach (CfgEdge e in cfg.Successors(queue.Dequeue()))
            {
                if (!seen.Add(e.ToBlock)) continue;
                if (missedSet.Contains(e.ToBlock)) live++;
                queue.Enqueue(e.ToBlock);
            }
        }
        return live;
    }

    /// <summary>
    /// The marker the structurer puts ahead of a region it could not reach.
    /// </summary>
    /// <remarks>
    /// Exact, because the marker is only emitted where <c>FlattenBlocks</c> is
    /// called - that is, for blocks the structured walk never visited. Counting
    /// statements instead, as a first attempt did, produced a negative total, which
    /// is the shape of a metric that is measuring the wrong thing.
    /// </remarks>
    private static int CountUnreachableRegions(AstBlock block)
    {
        int n = 0;
        foreach (AstStatement s in block.Statements)
        {
            if (s is AstComment { Text: "unreachable via structured control flow" }) n++;

            switch (s)
            {
                case AstBlock b: n += CountUnreachableRegions(b); break;
                case AstIf v:
                    n += CountUnreachableRegions(v.Then);
                    if (v.Else is not null) n += CountUnreachableRegions(v.Else);
                    break;
                case AstWhile v: n += CountUnreachableRegions(v.Body); break;
                case AstSwitch v:
                    foreach (AstSwitchCase c in v.Cases) n += CountUnreachableRegions(c.Body);
                    break;
                case AstTry v:
                    n += CountUnreachableRegions(v.TryBody) + CountUnreachableRegions(v.Catch.Body);
                    break;
            }
        }
        return n;
    }

    /// <summary>
    /// The emitted types, then the declarations for unbound helpers they referenced.
    /// </summary>
    private static IEnumerable<(string Path, string Source)> WithNamedHelpers(
        HlModule module, EmitOptions opts, Context context,
        IEnumerable<(string Path, string Source)> types)
    {
        foreach ((string Path, string Source) t in types) yield return t;

        if (EmitNamedHelpers(module, opts, context) is var (path, source))
            yield return (path, source);
    }

    private static IEnumerable<(string Path, string Source)> EmitSequential(
        HlModule module, EmitOptions opts, Context context)
    {
        for (int i = 0; i < module.Types.Length; i++)
        {
            if (!IsEmittable(module.Types[i], i, opts)) continue;
            if (EmitOne(module, i, opts, context) is var (path, source))
            {
                yield return (path, source);
            }
        }
    }

    private static IEnumerable<(string Path, string Source)> EmitParallel(
        HlModule module, EmitOptions opts, Context context)
    {
        // Bounded on purpose: the point of streaming is a flat memory profile, and an
        // unbounded channel over a 47k-type module would just move the buffer.
        var pending = System.Threading.Channels.Channel.CreateBounded<(string, string)>(
            new System.Threading.Channels.BoundedChannelOptions(opts.Parallelism * 4)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            });

        var work = new System.Collections.Concurrent.ConcurrentQueue<int>();
        for (int i = 0; i < module.Types.Length; i++)
            if (IsEmittable(module.Types[i], i, opts)) work.Enqueue(i);

        int remaining = opts.Parallelism;
        var workers = new List<Thread>(opts.Parallelism);

        for (int w = 0; w < opts.Parallelism; w++)
        {
            var thread = new Thread(() =>
            {
                while (work.TryDequeue(out int i))
                {
                    if (EmitOne(module, i, opts, context) is var (path, source))
                    {
                        // WriteAsync, not TryWrite: a bounded channel with the default
                        // full mode reports "full" instead of waiting, which silently
                        // drops declarations once the consumer falls behind.
                        pending.Writer.WriteAsync((path, source))
                            .AsTask().GetAwaiter().GetResult();
                    }
                }

                if (Interlocked.Decrement(ref remaining) == 0) pending.Writer.Complete();
            })
            { IsBackground = true };

            thread.Start();
            workers.Add(thread);
        }

        return Consume(pending.Reader, workers);
    }

    private static IEnumerable<(string Path, string Source)> Consume(
        System.Threading.Channels.ChannelReader<(string, string)> reader, List<Thread> workers)
    {
        // The enumeration owns the threads: abandoning it part-way is legitimate, and
        // background threads would otherwise still be writing after the caller left.
        try
        {
            while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (reader.TryRead(out var item)) yield return item;
        }
        finally
        {
            foreach (Thread thread in workers)
                if (thread.IsAlive) thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Whether a type is one this run should emit at all.</summary>
    private static bool IsEmittable(HlType type, int index, EmitOptions opts)
    {
        if (type is not (ObjectType or EnumType or AbstractType)) return false;

        string name = TypeName(type);
        // A skipped package is skipped wholesale — except for the handful of types a game
        // defines *inside* one, which would otherwise never be declared at all.
        if (IsSkipped(name, opts.SkipPackages) && !IsGameTypeInStdPackage(name)) return false;

        // Haxe declares these itself; the bytecode's copy would collide with it.
        if (opts.SkipStandardLibrary && EmitOptions.IsStandardLibrary(name)) return false;
        if (opts.PackageFilter is not null
            && !string.Equals(PackageOf(name), opts.PackageFilter, StringComparison.Ordinal)
            && !name.StartsWith(opts.PackageFilter + ".", StringComparison.Ordinal)) return false;

        // A companion holds its class's statics; it is not itself a type worth
        // declaring, and emitting it would collide with the owner's own name.
        return !IsCompanion(name);
    }

    /// <summary>Emits one type, or null when it produces nothing.</summary>
    private static (string Path, string Source)? EmitOne(
        HlModule module, int index, EmitOptions opts, Context context)
    {
        string? source = EmitType(module, index, opts, context);
        return source is null ? null : (PathFor(TypeName(module.Types[index])), source);
    }

    /// <summary>Emits one declaration, or null when the type is not emittable.</summary>
    public static string? EmitType(HlModule module, int typeIndex, EmitOptions? options = null) =>
        EmitType(module, typeIndex, options ?? new EmitOptions(), new Context(module));

    private static string? EmitType(
        HlModule module, int typeIndex, EmitOptions options, Context context) =>
        (uint)typeIndex >= (uint)module.Types.Length ? null
        : module.Types[typeIndex] switch
        {
            EnumType e => EmitEnum(module, e),
            AbstractType a => EmitAbstract(a),
            ObjectType o => EmitObject(module, o, options, context),
            _ => null,
        };

    // --- declarations --------------------------------------------------------

    private static string EmitEnum(HlModule module, EnumType type)
    {
        var sb = new StringBuilder();
        string name = TypeName(type);
        string pkg = PackageOf(name);

        if (pkg.Length > 0)
            sb.Append("package ").Append(PackageDeclaration(name)).Append(";\n\n");
        sb.Append("enum ").Append(HaxeTypeName(name));

        sb.Append(" {\n");

        // Constructor order is the index the bytecode reads with EnumIndex.
        foreach (HlEnumConstruct c in type.Constructs)
        {
            sb.Append('\t').Append(Identifier(c.Name));

            // Haxe requires a name on every constructor parameter. Bytecode v7
            // stores them; older bytecode keeps only the types, so one is
            // synthesized there.
            if (c.ParamTypes.Length > 0)
            {
                var used = new HashSet<string>(StringComparer.Ordinal);
                var parameters = c.ParamTypes.Select((t, i) =>
                {
                    int ni = i < c.ParamNames.Length ? c.ParamNames[i] : -1;
                    string? raw = (uint)ni < (uint)module.Strings.Length ? module.Strings[ni] : null;

                    string name = raw is not null ? Identifier(raw) : $"arg{i}";
                    while (!used.Add(name)) name += "_";
                    return $"{name}: {HaxeType(module, t)}";
                });

                sb.Append('(').Append(string.Join(", ", parameters)).Append(')');
            }

            sb.Append(";\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    private static string EmitAbstract(AbstractType type)
    {
        // HL abstracts are runtime-tagged values with no Haxe equivalent to declare;
        // hl.Abstract binds the runtime identity, which is what matters for casts.
        string name = type.Name;
        return $"abstract {HaxeTypeName(name)}(hl.Abstract<\"{name}\">) {{}}\n";
    }

    private static string EmitObject(
        HlModule module, ObjectType type, EmitOptions options, Context context)
    {
        var sb = new StringBuilder();
        string name = type.Name;
        string pkg = PackageOf(name);

        if (pkg.Length > 0)
            sb.Append("package ").Append(PackageDeclaration(name)).Append(";\n\n");

        if (type.IsStruct) sb.Append("@:structInit ");
        sb.Append("class ").Append(HaxeTypeName(name));

        // One scope for the whole declaration, so a shape broken anywhere in it -
        // a field, a signature, a body - is declared once at the end.
        var scope = new TypeScope();

        // Closures whose literal turned out to reference itself. Those need a
        // name to call, so they are the only ones that get a declaration.
        var selfReferential = new SortedSet<int>();

        // Global slots no type declares. The bytecode's value is not in the model,
        // so the slot is declared rather than invented.
        var unlinkedGlobals = new SortedSet<int>();

        var bases = new List<string>();
        if (type.SuperIndex is int sup && (uint)sup < (uint)module.Types.Length
            && module.Types[sup] is ObjectType baseType)
            bases.Add(TypeReference(TypeName(baseType)));
        if (bases.Count > 0) sb.Append(" extends ").Append(bases[0]);

        // A virtual type used as a supertype has no Haxe name, so it is emitted as an
        // inline structural type - which is exactly what a virtual type is.
        var ifaces = new List<string>();
        if (type.SuperIndex is int s2 && (uint)s2 < (uint)module.Types.Length
            && module.Types[s2] is VirtualType vt)
            ifaces.Add(VirtualTypeExpression(module, vt, 0, scope));
        if (ifaces.Count > 0) sb.Append(ifaces.Count > 1 ? " implements " : " implements ")
            .Append(string.Join(", ", ifaces));

        sb.Append(" {\n");

        // Fields, in slot order.
        foreach (HlField f in type.Fields)
            sb.Append('\t').Append("public var ").Append(Identifier(f.Name)).Append(':')
              .Append(HaxeTypeAt(module, f.TypeIndex, 0, scope)).Append(";\n");

        if (type.Fields.Length > 0) sb.Append('\n');

        // Methods, in proto-slot order.
        foreach (HlProto p in type.Protos)
        {
            // Haxe models the constructor as new(); HL keeps it in the companion's
            // fields, and it can also show up in the proto table. Emitting it from
            // either place produces a duplicate.
            if (IsConstructorSlot(p.Name)) continue;
            if (!context.Functions.TryGetValue(p.FunctionIndex, out HlFunction? fn)) continue;
            if (!options.Bodies)
            {
                sb.Append('\t').Append(Signature(module, p, fn, scope)).Append(";\n");
                continue;
            }
            EmitMethod(context, p, fn, sb, options, scope, selfReferential, unlinkedGlobals);
        }

        EmitStatics(context, type, sb, options, scope, selfReferential, unlinkedGlobals);

        // A closure written inline can still call itself, and an inline literal has
        // no name to call. Those few get a declaration; everything else reads where
        // it is used.
        EmitRecursiveClosureDecls(context, selfReferential, sb, scope);
        EmitUnlinkedGlobals(context, unlinkedGlobals, sb, scope);

        sb.Append("}\n");

        // A recursive structural type has to be declared to be referencable, and the
        // only place it can be declared is beside the type that introduced it.
        foreach ((string alias, VirtualType shape) in scope.Aliases)
            sb.Append('\n').Append("typedef ").Append(alias).Append(" = ")
              .Append(VirtualTypeExpression(module, shape, 0, new TypeScope())).Append(";\n");

        return sb.ToString();
    }

    private static void EmitMethod(
        Context context, HlProto proto, HlFunction fn, StringBuilder sb,
        EmitOptions options, TypeScope scope, ISet<int>? selfReferential = null,
        ISet<int>? unlinkedGlobals = null)
        => EmitMethod(context, proto.Name, fn, sb, options, isStatic: false, scope, selfReferential, unlinkedGlobals);

    private static void EmitMethod(
        Context context, string name, HlFunction fn, StringBuilder sb,
        EmitOptions options, bool isStatic, TypeScope scope, ISet<int>? selfReferential = null,
        ISet<int>? unlinkedGlobals = null)
    {
        HlModule module = context.Module;

        // The same names the signature declares must be in scope for the body, or it
        // would introduce them a second time.
        var declared = new HashSet<string>(StringComparer.Ordinal);
        int skip = isStatic ? 0 : 1;

        sb.Append('\t').Append("public ").Append(isStatic ? "static function " : "function ")
          .Append(Identifier(name))
          .Append(Parameters(module, fn, skip, declared, scope))
          .Append(" : ").Append(ReturnTypeText(module, fn.Type.ReturnType, 0, scope))
          .Append(" {\n");
        // A method's register 0 is the receiver; a static's is an ordinary argument.
        EmitBody(context, fn, sb, declared, thisRegister: isStatic ? -1 : 0, scope: scope, selfReferential, unlinkedGlobals);
        sb.Append('\t').Append("}\n\n");
    }

    /// <summary>Writes a function's decompiled body, indented one level.</summary>
    private static void EmitBody(
        Context context, HlFunction fn, StringBuilder sb, IReadOnlySet<string> declared,
        int thisRegister = -1, TypeScope? scope = null, ISet<int>? selfReferential = null,
        ISet<int>? unlinkedGlobals = null)
    {
        HlModule module = context.Module;
        try
        {
            var cfg = GraphBuilder.Build(fn);
            var doms = DominatorTree.Compute(cfg);
            var pdoms = PostDominatorTree.Compute(cfg);
            var loops = LoopForest.Build(cfg, doms);
            var ast = Decompiler.AstBuilder.StructureFunction(cfg, doms, pdoms, loops, BuildLowering(context, fn));
            ast = Decompiler.AstTidy.Simplify(ast);

            var printer = new HaxePrinter(new PrintOptions
            {
                DeclareLocals = true,
                PreDeclared = declared,
                ThisRegister = thisRegister,
                HaxeSyntax = true,
                HoistLocals = true,
                WrittenGlobals = context.WrittenGlobals,
                InlinedGlobals = context.InlinedGlobals,
                AnonymousFunctionLiteral = ref1 => ClosureLiteral(context, ref1, scope, selfReferential ?? NoClosures),
                UnresolvedCallName = fi => NamedHelperFor(context, fi, scope, selfReferential ?? NoClosures),
            });

            foreach (PrintedLine line in printer.PrintTo(ast))
                sb.Append('\t').Append('\t').Append(line.Text).Append('\n');

            if (unlinkedGlobals is not null)
                foreach (int slot in printer.UnresolvedGlobals) unlinkedGlobals.Add(slot);

        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A function that will not lower still has to leave a compilable body.
            sb.Append("\t\t// body not emitted: ").Append(ex.GetType().Name).Append('\n');
            string fallback = ReturnFallback(module, fn.Type.ReturnType);
            if (fallback.Length > 0) sb.Append("\t\treturn ").Append(fallback).Append(";\n");
        }
    }

    /// <summary>A value of the method's declared return type, for a body that is lost.</summary>
    private static string ReturnFallback(HlModule module, int returnType)
    {
        string t = HaxeType(module, returnType);
        if (t == "Void") return "";
        return t == "Float" ? "cast 0.0" : "cast null";
    }

    private static IrLowering BuildLowering(Context context, HlFunction fn) =>
        new(fn, context.Module, context.Names.FunctionNames,
            Analysis.VariableNames.Build(fn, context.Module),
            context.Globals);

    /// <summary>
    /// Statics live on the companion (<c>$Class</c>) rather than the class itself, so a
    /// declaration has to pull them across or they are silently lost.
    /// </summary>
    /// <summary>
    /// An anonymous function written inline, as a Haxe arrow function, where it is
    /// assigned.
    /// <para>
    /// The bytecode has the body - it is in the function table under the same
    /// findex - so there is no reason to emit a name and a stub. Writing the literal
    /// at the use site reads the way the original source did: you see what is being
    /// assigned without going looking for it.
    /// </para>
    /// </summary>
    private static readonly ISet<int> NoClosures = new HashSet<int>();

    /// <summary>
    /// Declares the closures whose inline literal refers to itself. The inner
    /// reference needs a name, so the closure is declared on the class rather than
    /// written out at the use site.
    /// </summary>
    private static void EmitRecursiveClosureDecls(
        Context context, SortedSet<int> findexes, StringBuilder sb, TypeScope scope)
    {
        HlModule module = context.Module;

        foreach (int fi in findexes)
        {
            if (!context.Functions.TryGetValue(fi, out HlFunction? fn)) continue;

            var names = Analysis.VariableNames.Build(fn, module);
            var argTypes = new List<string>();
            var argNames = new List<string>();
            for (int i = 0; i < fn.Type.ArgTypes.Length; i++)
            {
                string n = Identifier(names.NameAt(i, 0) ?? "a" + i);
                argTypes.Add($"{n}: {HaxeTypeAt(module, fn.Type.ArgTypes[i], 0, scope)}");
                argNames.Add(n);
            }

            string location = ModuleNames.SourceLocation(module, fn);
            sb.Append('\t').Append("/* ")
              .Append(location.Length > 0 ? $"fn#{fi} ({location})" : $"fn#{fi}")
              .Append(" - recursive closure */\n");
            sb.Append('\t').Append("public static var ").Append(AnonymousFunctionName(fi))
              .Append(":(").Append(string.Join(", ", argTypes)).Append(") -> ")
              .Append(ReturnTypeText(module, fn.Type.ReturnType, 0, scope))
              .Append(";\n\n");
        }
    }

    /// <summary>
    /// Declares a placeholder for each global slot the bytecode references but no
    /// type claims.
    /// <para>
    /// The slot's value is not in the model — the reader keeps only a type index per
    /// global — so there is nothing to emit. Declaring it as <c>Dynamic</c> makes
    /// the reference resolve and keeps the slot visible by name, which is more than
    /// a bare <c>g1234</c> did.
    /// </para>
    /// </summary>
    private static void EmitUnlinkedGlobals(
        Context context, SortedSet<int> slots, StringBuilder sb, TypeScope scope)
    {
        HlModule module = context.Module;

        foreach (int slot in slots)
        {
            // The slot's declared type, where it is one. Dynamic when the index is
            // out of range or the type is not something a field can hold.
            string type = (uint)slot < (uint)module.Globals.Length
                ? HaxeTypeAt(module, module.Globals[slot], 0, scope)
                : "Dynamic";
            if (type.Contains('<') || type.Length == 0) type = "Dynamic";

            // Two different situations, and conflating them is what made the original comment
            // Three cases, and the comment used to conflate them. The *type* is always known -
            // it comes from the module's global table above. The *value* is known for
            // the slots the init function fills and that the evaluator can follow, and
            // for every other slot nothing ever writes, so it is null at runtime.
            Analysis.GlobalInitialiser? value = context.Initialisers?.ValueAt(slot);

            sb.Append('\t').Append("/* global ").Append(slot).Append(": ").Append(type);
            if (value is not null)
            {
                // Two different provenances, and naming the wrong one is the kind of
                // comment that sends the next reader hunting for a store that does
                // not exist: 24,170 of these values come from the module's constant
                // table, and no instruction anywhere writes them.
                sb.Append(context.InitialisedGlobals.Contains(slot) && !context.InitStores.Contains(slot)
                    ? " - value recovered from the module's constant table */\n"
                    : " - value recovered from the module's init function */\n");
            }
            else if (context.InitialisedGlobals.Contains(slot))
                sb.Append(" - initialised at runtime; value not recovered */\n");
            else
                sb.Append(" - never initialised, so null at runtime */\n");

            sb.Append('\t').Append("public static var g").Append(slot)
              .Append(':').Append(type);

            // Only a value the evaluator actually modelled is written out. A guessed
            // one compiles, runs, and is wrong - worse than the placeholder.
            if (value is not null && value.Text.Length > 0)
                sb.Append(" = ").Append(value.Text);

            sb.Append(";\n\n");
        }
    }

    /// <summary>
    /// Closures whose literal is being written on this thread. Emission is
    /// parallel, so this cannot be shared.
    /// </summary>
    [ThreadStatic]
    private static HashSet<int>? _closuresInProgress;

    private static HashSet<int> ClosuresInProgress =>
        _closuresInProgress ??= [];

    /// <summary>
    /// A class holding the functions no type binds, so their calls still resolve.
    /// </summary>
    /// <remarks>
    /// These are stdlib helpers the Haxe compiler emits without binding them to
    /// anything, so the decompiler has a findex and a source location but no
    /// <c>Type::member</c> to call. Emitting one named function per findex keeps the
    /// call in the output: the reader recompiles it as a call rather than as the N
    /// inlined copies a body-at-each-call-site would produce.
    /// </remarks>
    /// <summary>The class the unbound helpers are declared on.</summary>
    private const string UnboundHelpersClass = "_UnboundHelpers";

    private static (string Path, string Source)? EmitNamedHelpers(
        HlModule module, EmitOptions opts, Context context)
    {
        if (context.NamedHelpers.IsEmpty) return null;

        // No header here: the caller prepends one to every emitted file, exactly as it
        // does for a type. Adding it too is how the file ended up with two.
        var sb = new StringBuilder();
        sb.Append("//\n");
        sb.Append("// Functions the module calls that no type binds: stdlib helpers the\n");
        sb.Append("// Haxe compiler emitted without a name the bytecode records. Each is emitted\n");
        sb.Append("// once, with its body, so the call sites keep calling something.\n");
        sb.Append("class ").Append(UnboundHelpersClass).Append(" {\n");

        var unlinkedGlobals = new SortedSet<int>();
        foreach (int findex in context.NamedHelpers.Keys.Order())
        {
            if (!context.Functions.TryGetValue(findex, out HlFunction? fn)) continue;

            var names = Analysis.VariableNames.Build(fn, module);
            var argTypes = new List<string>();
            var argNames = new List<string>();
            for (int i = 0; i < fn.Type.ArgTypes.Length; i++)
            {
                string n = Identifier(names.NameAt(i, 0) ?? "a" + i);
                argTypes.Add($"{n}: {HaxeTypeAt(module, fn.Type.ArgTypes[i], 0, null)}");
                argNames.Add(n);
            }

            sb.Append("\tpublic static function ").Append(AnonymousFunctionName(findex))
              .Append('(').Append(string.Join(", ", argTypes)).Append(')')
              .Append(" : ").Append(ReturnTypeText(module, fn.Type.ReturnType, 0, null))
              .Append(" {\n");

            var declared = new HashSet<string>(argNames, StringComparer.Ordinal);
            var body = new StringBuilder();
            EmitBody(context, fn, body, declared,
                thisRegister: -1, scope: null, selfReferential: NoClosures,
                unlinkedGlobals: unlinkedGlobals);

            foreach (string line in body.ToString().Split('\n'))
            {
                if (line.Length == 0) continue;
                sb.Append('\t').Append(line).Append('\n');
            }
            sb.Append("\t}\n\n");
        }

        // A helper body can read a global no type declares. Those would otherwise be
        // emitted into whichever type happened to call it, and inlined helpers have
        // no such type - so they are declared here or the call site resolves nothing.
        EmitUnlinkedGlobals(context, unlinkedGlobals, sb, null);

        sb.Append("}\n");
        return (UnboundHelpersClass + ".hx", sb.ToString());
    }

    /// <summary>
    /// A name to call for a function no type binds, registering it for declaration.
    /// </summary>
    /// <remarks>
    /// Null when the body cannot be emitted as one — it reads <c>this</c>, so the
    /// receiver would have to become a parameter, and the printer names that register
    /// <c>this</c> unconditionally. Those 223 sites keep the unresolved marker rather
    /// than a declaration that would not compile.
    /// </remarks>
    private static string? NamedHelperFor(
        Context context, int findex, TypeScope scope, ISet<int> selfReferential)
    {
        if (!context.Functions.TryGetValue(findex, out HlFunction? fn)) return null;
        if (fn.Type.ArgTypes.Length == 0) return null;
        if (ReadsThis(fn)) return null;

        context.NamedHelpers.TryAdd(findex, 0);

        // Qualified: the declaration lands on `_UnboundHelpers`, so the bare name
        // would not resolve at the call site.
        return UnboundHelpersClass + "." + AnonymousFunctionName(findex);
    }

    /// <summary>Whether a function's body depends on its receiver.</summary>
    private static bool ReadsThis(HlFunction fn)
    {
        foreach (HlInstruction ins in fn.Instructions)
            if (ins.Opcode is HlOpcode.GetThis or HlOpcode.SetThis or HlOpcode.CallThis)
                return true;
        return false;
    }

    private static string? ClosureLiteral(
        Context context, FuncRefExpr f, TypeScope scope, ISet<int> selfReferential)
    {
        int findex = f.FIndex;
        if (!context.Functions.TryGetValue(findex, out HlFunction? fn)) return null;

        // A closure that reaches itself would recurse forever through here. The
        // inner reference is written as a name instead, and the findex is recorded
        // so a declaration is emitted for exactly those.
        var inProgress = ClosuresInProgress;
        if (!inProgress.Add(findex))
        {
            selfReferential.Add(findex);
            return AnonymousFunctionName(findex);
        }

        try
        {
            return ClosureLiteralBody(context, fn, findex, scope, selfReferential);
        }
        finally
        {
            inProgress.Remove(findex);
        }
    }

    private static string ClosureLiteralBody(
        Context context, HlFunction fn, int findex, TypeScope scope, ISet<int> selfReferential)
    {
        HlModule module = context.Module;

        var ftype = fn.Type;
        var names = Analysis.VariableNames.Build(fn, module);

        // The same recovered names a method's parameters get, because the body
        // resolves its argument registers through the same table. Naming the literal
        // `a0, a1` while the body says `s` would leave `s` undeclared.
        var argTypes = new List<string>();
        var argNames = new List<string>();
        for (int i = 0; i < ftype.ArgTypes.Length; i++)
        {
            string n = Identifier(names.NameAt(i, 0) ?? "a" + i);
            argTypes.Add($"{n}: {HaxeTypeAt(module, ftype.ArgTypes[i], 0, scope)}");
            argNames.Add(n);
        }

        var body = new StringBuilder();
        var declared = new HashSet<string>(argNames, StringComparer.Ordinal);
        EmitBody(context, fn, body, declared, thisRegister: -1, scope, selfReferential);

        var sb = new StringBuilder();
        sb.Append("function(").Append(string.Join(", ", argNames)).Append(") {\n");
        foreach (string line in body.ToString().Split('\n'))
        {
            if (line.Length == 0) continue;
            sb.Append('\t').Append(line).Append('\n');
        }
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// Every slot a companion declares: the fields it names, plus any binding that
    /// points past them.
    /// </summary>
    /// <remarks>
    /// Iterating bindings alone misses every static constant, because a constant has
    /// a slot and a type but no function behind it. In this module that is 56 of
    /// `Const`'s 64 slots, and every one is listed in the gamelib.
    /// </remarks>
    private static IEnumerable<int> CompanionSlots(ObjectType? owner, int ancestorFields)
    {
        if (owner is null) return [];

        // `HlField` carries only a name and a type - its slot is its position - so a
        // field at index i occupies slot ancestorFields + i, which is the same mapping
        // `BindingName` uses on the other side.
        var slots = new SortedSet<int>();
        for (int i = 0; i < owner.Fields.Length; i++) slots.Add(ancestorFields + i);
        foreach (HlBinding b in owner.Bindings) slots.Add(b.FieldIndex);

        return slots;
    }

    private static void EmitStatics(
        Context context, ObjectType type, StringBuilder sb, EmitOptions options,
        TypeScope scope, ISet<int>? selfReferential = null, ISet<int>? unlinkedGlobals = null)
    {
        HlModule module = context.Module;
        // game.Shape -> game.$Shape
        string companion = Core.Analysis.ModuleNames.CompanionNameOf(type.Name);
        ObjectType? owner = null;
        foreach (HlType t in module.Types)
            if (t is ObjectType o && o.Name == companion) { owner = o; break; }
        int ancestorFields = owner is null
            ? 0
            : Core.Analysis.ModuleNames.AncestorFieldCount(module, owner);
        var emitted = new List<string>();

        // Haxe allows exactly one new(). HashLink can expose the constructor through
        // more than one slot, so only the first is emitted - a second would be a
        // duplicate-declaration error rather than a faithful rendering.
        bool constructorEmitted = false;

        // A companion's slots are its *fields*; a binding is what ties one to code. A
        // static field with no binding - a constant, which is every `Const.*` in
        // this game - has a name and a type and no body, so it never appears in
        // `Bindings` and iterating bindings alone declared none of them: 56 of
        // `Const`'s statics exist in the gamelib and none reached the tree.
        //
        // So every slot is declared, and the bindings then supply the code.
        foreach (int slot in CompanionSlots(owner, ancestorFields))
        {
            int local = slot - ancestorFields;
            var slots = owner?.Fields ?? [];
            string field = owner is null
                ? $"field[{slot}]"
                : Core.Analysis.ModuleNames.BindingName(slots, slot, ancestorFields);

            // The binding, if this slot has one, supplies the code. Most do not: a
            // constant has a value and a type but nothing to decompile.
            HlBinding? b = owner?.Bindings.FirstOrDefault(x => x.FieldIndex == slot);

            // A slot may name data rather than code. Without a function behind it there
            // is nothing to decompile, so it is declared as a variable instead of being
            // given a fabricated function that returns null.
            if (b is null || !context.Functions.TryGetValue(b.FunctionIndex, out HlFunction? fn))
            {
                int fieldType = local >= 0 && local < slots.Length
                    ? slots[local].TypeIndex
                    : -1;
                // A constant's value lives in the module's init function, stored onto
                // the companion. Recovering it turns `STENCIL_NONE:Int;` back into the
                // source's `STENCIL_NONE = 0;`.
                Analysis.GlobalInitialiser? initial =
                    context.Initialisers?.StaticAt(companion, slot);

                sb.Append('\t').Append("public static var ").Append(Identifier(field));
                if (fieldType >= 0) sb.Append(':').Append(HaxeTypeAt(module, fieldType, 0, scope));

                // Only a value actually recovered. A guess here compiles and lies.
                if (initial is not null && initial.Text.Length > 0)
                    sb.Append(" = ").Append(initial.Text);

                sb.Append(";\n\n");
                emitted.Add(field);
                continue;
            }

            // A void function whose first argument is the owning class is its
            // constructor; anything else on the companion is a static method.
            bool isConstructor =
                (uint)fn.Type.ReturnType < (uint)module.Types.Length
                && module.Types[fn.Type.ReturnType] is PrimitiveType { Kind: PrimitiveKind.Void }
                && fn.Registers.Length > 0
                && fn.Registers[0] is ObjectType self
                && self.Name == type.Name;

            // A companion slot pointing at the constructor is not necessarily the
            // constructor: `h3d.VectorImpl` declares `new` from its own proto table
            // *and* has a companion slot on the same function, which the bytecode
            // calls statically (that is how an impl class is used). Emitting it as a
            // second `new` would be a duplicate, and dropping it left 1,545 calls
            // naming a member the class did not declare - the function the call sites
            // had named `field[4]`.
            bool classDeclaresCtor = DeclaresConstructor(context, type);

            if (isConstructor && !classDeclaresCtor)
            {
                // One `new()` only, however many slots point at the constructor.
                if (constructorEmitted) continue;
                constructorEmitted = true;

                var ctorDeclared = new HashSet<string>(StringComparer.Ordinal);
                sb.Append('\t').Append("public function new")
                  .Append(Parameters(module, fn, 1, ctorDeclared, scope))
                  .Append(" {\n");
                EmitBody(context, fn, sb, ctorDeclared, thisRegister: 0, scope: scope, selfReferential, unlinkedGlobals);
                sb.Append('\t').Append("}\n\n");
                continue;
            }

            // A slot that merely carries a constructor's name, without being one.
            if (IsConstructorSlot(field)) continue;

            emitted.Add(field);
            EmitMethod(context, field, fn, sb, options, isStatic: true, scope, selfReferential, unlinkedGlobals);

        }

        // Haxe rejects `new C()` outright unless the class declares a constructor,
        // and a class whose companion the optimiser dropped has none to recover.
        // An empty body is what the implicit constructor already was.
        if (!constructorEmitted)
            sb.Append("\tpublic function new() {}\n\n");
    }

    private static string Signature(
        HlModule module, HlProto proto, HlFunction fn, TypeScope scope,
        ICollection<string>? declared = null) =>
        "public function " + Identifier(proto.Name)
        + Parameters(module, fn, 1, declared, scope)
        + " : " + HaxeTypeAt(module, fn.Type.ReturnType, 0, scope);

    /// <summary>
    /// Parameter list, optionally dropping the receiver at index 0. Names come from
    /// the same VariableNames index the body renders through, so a signature and the
    /// body that reads it always agree.
    /// </summary>
    private static string Parameters(
        HlModule module, HlFunction fn, int skip, ICollection<string>? declared = null,
        TypeScope? scope = null)
    {
        var names = Analysis.VariableNames.Build(fn, module);
        var sb = new StringBuilder("(");

        for (int i = skip; i < fn.Type.ArgTypes.Length; i++)
        {
            if (i > skip) sb.Append(", ");

            // Parameters are live from the function's entry, so offset 0 resolves them.
            string name = Identifier(names.NameAt(i, 0) ?? "a" + i);
            declared?.Add(name);
            sb.Append(name).Append(':').Append(HaxeTypeAt(module, fn.Type.ArgTypes[i], 0, scope));
        }
        return sb.Append(')').ToString();
    }

    // --- type expressions ----------------------------------------------------

    /// <summary>
    /// Renders a bytecode type index as a Haxe type expression. Type indices reach
    /// here from everywhere, so they are resolved against the module first.
    /// </summary>
    public static string HaxeType(HlModule module, int typeIndex) => HaxeTypeAt(module, typeIndex, 0);

    /// <summary>
    /// A type's Haxe spelling where there is no module to resolve indices against -
    /// the printer's <c>new</c>, <c>cast</c> and type-value positions. Those need the
    /// same spelling the declarations use, or a type that is valid in a signature
    /// turns into a parse error in a body.
    /// </summary>
    public static string HaxeTypeName(HlType type) => HaxeType(Empty, type, 0, null);

    /// <summary>
    /// A type as a *value* — the class reference itself, not its type expression.
    /// <para>
    /// HashLink's `Type` opcode puts a class reference in a register. Written as a
    /// type it would be <c>Array&lt;Dynamic&gt;</c>, which is not an expression:
    /// Haxe wants the bare class. A type with no class form — a primitive, a
    /// structural shape — has no reference to name, so it is recorded as null
    /// rather than guessed at.
    /// </para>
    /// </summary>
    public static string ClassReference(HlType type)
    {
        string name = HaxeTypeName(type);

        int open = name.IndexOf('<', StringComparison.Ordinal);
        if (open >= 0) name = name[..open];

        // A bare primitive is a value in Haxe, not a class reference; a structural
        // type has no class at all.
        bool hasClassForm = type is ObjectType or EnumType or AbstractType;
        return hasClassForm && !name.Contains('{', StringComparison.Ordinal)
            ? name
            : $"null /* runtime type: {name} */";
    }

    // Enough of a module to render a type that needs no lookup. A virtual type
    // rendered here resolves its fields to Dynamic rather than inlining them,
    // which is the honest answer without the table.
    private static readonly HlModule Empty = new(
        new HlHeader(4, HlFeatureFlags.None), [], [], [], [], [], [], [], [], [], 0, []);

    /// <summary>
    /// Threaded through type rendering: the shapes on the current path, and the
    /// recursive ones that had to be broken and so need declaring.
    /// </summary>
    internal sealed class TypeScope
    {
        public HashSet<VirtualType> Expanding { get; } = [];

        private readonly Dictionary<string, VirtualType> _aliases = [];

        public string Alias(VirtualType v)
        {
            string name = RecursiveAliasName(v);
            _aliases[name] = v;
            return name;
        }

        /// <summary>The shapes broken on this path, in the order they were broken.</summary>
        public IReadOnlyList<(string Name, VirtualType Shape)> Aliases =>
            [.. _aliases.Select(kv => (kv.Key, kv.Value))];
    }

    /// <summary>
    /// A type as it appears in return position, parenthesised when it is itself a
    /// function type.
    /// <para>
    /// Written bare, <c>() -&gt; (Int, Bool) -&gt; Void</c> parses as a function
    /// taking Int and returning a function taking Bool, so the comma lands where the
    /// parser is not expecting one. This applies wherever a type sits in return
    /// position, not only inside another function type.
    /// </para>
    /// </summary>
    private static string ReturnTypeText(
        HlModule module, int typeIndex, int depth, TypeScope? scope)
    {
        string text = HaxeTypeAt(module, typeIndex, depth, scope);
        bool isFunction = (uint)typeIndex < (uint)module.Types.Length
            && module.Types[typeIndex] is FunctionType;
        return isFunction ? $"({text})" : text;
    }

    private static string VirtualTypeExpression(
        HlModule module, VirtualType v, int depth, TypeScope? scope)
    {
        scope ??= new TypeScope();

        // Equality on the shape itself, not on identity: two structurally identical
        // fields of the same shape are still a recursion if they sit on one path.
        if (!scope.Expanding.Add(v))
            return scope.Alias(v);

        try
        {
            var fields = v.Fields.Select(f =>
                $"{Identifier(f.Name)}: {HaxeTypeAt(module, f.TypeIndex, depth + 1, scope)}");
            return $"{{ {string.Join(", ", fields)} }}";
        }
        finally
        {
            scope.Expanding.Remove(v);
        }
    }

    /// <summary>
    /// A stable, usable stand-in for a recursive shape. Hashlink gives an anonymous
    /// virtual type no name to fall back on, so one is derived from its fields -
    /// two different shapes must not collide, and the same shape must always get
    /// the same name or the output refers to types it never declares.
    /// </summary>
    private static string RecursiveAliasName(VirtualType v)
    {
        // FNV-1a over the field names and their type indices: short, stable across
        // runs, and distinct between shapes in practice.
        uint hash = 2166136261;
        foreach (HlField f in v.Fields)
        {
            foreach (char c in f.Name) hash = (hash ^ c) * 16777619;
            hash = (hash ^ (uint)f.TypeIndex) * 16777619;
        }

        return $"RecursiveShape_{hash:x8}";
    }

    private static string HaxeTypeAt(
        HlModule module, int typeIndex, int depth, TypeScope? scope = null)
{
    if ((uint)typeIndex < (uint)module.Types.Length)
    {
        var t = module.Types[typeIndex];
        return HaxeType(module, t, depth, scope);
    }
    return "Dynamic";
    }

    internal static string HaxeType(
        HlModule module, HlType type, int depth, TypeScope? scope = null)
    {
        if (depth > 16) return "Dynamic";

        switch (type)
        {
            // A virtual type has no name of its own; Haxe spells it as a structural
            // type. That inlines, except where the shape recurses - the scope breaks
            // that with a named alias declared beside the type that introduced it.
            case VirtualType v: return VirtualTypeExpression(module, v, depth, scope);

            case PrimitiveType p: return p.Kind switch
            {
                PrimitiveKind.Void => "Void",
                PrimitiveKind.U8 => "hl.UI8",
                PrimitiveKind.U16 => "hl.UI16",
                PrimitiveKind.I32 => "Int",
                PrimitiveKind.I64 => "haxe.Int64",
                PrimitiveKind.F32 or PrimitiveKind.F64 => "Float",
                PrimitiveKind.Bool => "Bool",
                PrimitiveKind.Bytes => "hl.Bytes",
                PrimitiveKind.Dyn or PrimitiveKind.DynObj or PrimitiveKind.Guid => "Dynamic",
                PrimitiveKind.Array => "Array<Dynamic>",
                PrimitiveKind.Type => "hl.BaseType",
                _ => "Dynamic",
            };

            case ObjectType o: return HaxeHlType(TypeName(o), depth, scope);

            case EnumType e: return TypeReference(TypeName(e));

            case AbstractType a: return OpaqueHandle(a.Name) ?? TypeReference(a.Name);

            case FunctionType f:
            {
                var parts = f.ArgTypes.Select(t => HaxeTypeAt(module, t, depth + 1, scope));
                return $"({string.Join(", ", parts)}) -> "
                     + ReturnTypeText(module, f.ReturnType, depth + 1, scope);
            }

            case ReferenceType r:
            {
                string inner = HaxeTypeAt(module, r.InnerTypeIndex, depth + 1, scope);
                return r.Kind switch
                {
                    // See the RefExpr note in HaxePrinter: a `ref<T>` is an
                    // out-parameter artifact, and Haxe source names the inner type.
                    ReferenceKind.Ref => inner,
                    ReferenceKind.Null => $"Null<{inner}>",
                    _ => inner,
                };
            }
        }
        return "Dynamic";
    }

    /// <summary>The simple name of a type (after the last dot).</summary>
    public static string SimpleName(string qualifiedName)
    {
        int dot = qualifiedName.LastIndexOf('.');
        return dot < 0 ? qualifiedName : qualifiedName[(dot + 1)..];
    }

    /// <summary>Package prefix of a qualified name.</summary>
    public static string PackageOf(string qualifiedName)
    {
        int dot = qualifiedName.LastIndexOf('.');
        return dot < 0 ? "" : qualifiedName[..dot];
    }

    /// <summary>Full qualified name of a type.</summary>
    public static string TypeName(HlType type) => type switch
    {
        ObjectType o => o.Name,
        EnumType e => e.Name,
        AbstractType a => a.Name,
        _ => "Dynamic",
    };

    /// <summary>Whether a qualified name belongs to a skipped package.</summary>
    public static bool IsSkipped(string qualifiedName, IReadOnlySet<string> skipPackages)
    {
        string package = PackageOf(qualifiedName);
        while (package.Length > 0)
        {
            if (skipPackages.Contains(package)) return true;
            int dot = package.LastIndexOf('.');
            package = dot < 0 ? "" : package[..dot];
        }
        return false;
    }

    /// <summary>A companion is the type that holds a class's statics, named by prefixing the
    /// simple segment with a dollar - <c>game.$Shape</c>, not <c>$game.Shape</c>.</summary>
    public static bool IsCompanion(string qualifiedName)
    {
        string simple = SimpleName(qualifiedName);
        return simple.Length > 1 && simple[0] == '$';
    }

    /// <summary>Slot names Haxe uses for a constructor. Emitted once, from the companion.</summary>
    private static bool IsConstructorSlot(string name) =>
        name == "new" || name == "__new__";

    /// <summary>
    /// Bytecode names may collide with Haxe keywords or start with a digit, and an
    /// unresolved reference carries its source location - <c>fn#12 (A.hx:3)</c>.
    /// Neither a location nor a <c>#</c> is part of an identifier, so the suffix is
    /// dropped and whatever remains is reduced to legal characters. Left raw, these
    /// reach the parser as <c>this.fn#12 (A.hx:3)</c>, which is not a member name.
    /// </summary>
    public static string Identifier(string name)
    {
        int at = name.IndexOf(" (", StringComparison.Ordinal);
        if (at >= 0) name = name[..at];

        // HashLink marks a dynamically-linked native by prefixing its name with `?`.
        // That is linker metadata, not part of the name, and it is not something the
        // Haxe parser will accept anywhere an identifier is expected.
        name = name.TrimStart('?');

        // `$` is legal in a Haxe identifier but not in a field name - the bytecode's
        // `mti._$cdbtype` becomes `_$cdbtype`, which the parser rejects in both a
        // class body and an anonymous structure.
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');

        string result = sb.ToString();
        if (result.Length == 0) return "_";
        if (!char.IsAsciiLetter(result[0]) && result[0] != '_') return "_" + result;
        return Keywords.Contains(result) ? result + "_" : result;
    }

    /// <summary>
    /// The HashLink C ABI's own handle types - `hl_int64_map`, `hl_mutex`,
    /// `hl_socket` - have no spelling in Haxe's standard library: `hl` keeps them
    /// behind its own declarations, so naming one directly is a parse error.
    /// An opaque handle over the runtime name is the form that compiles, and it is
    /// the same binding the emitter already writes for a real abstract type.
    /// </summary>
    /// <returns>The type expression, or null when the name is not such a handle.</returns>
    /// <summary>
    /// Whether the class body already emits a <c>new</c> from its own proto table.
    /// </summary>
    /// <remarks>
    /// Haxe allows exactly one constructor, so a companion slot that points at the
    /// same function has to become something else. Whether it does depends on this:
    /// with a <c>new</c> already present the slot is a static allocator, and dropping
    /// it was how 1,545 calls came to name a member that was never declared.
    /// </remarks>
    private static bool DeclaresConstructor(Context context, ObjectType type)
    {
        foreach (HlProto p in type.Protos)
            if (IsConstructorSlot(p.Name) && context.Functions.ContainsKey(p.FunctionIndex))
                return true;

        return false;
    }

    /// <summary>
    /// Types living in a standard-library package that are <em>not</em> part of the
    /// standard library, and so must still be emitted.
    /// </summary>
    /// <remarks>
    /// The package is skipped wholesale because redeclaring Haxe's own <c>haxe.*</c>
    /// and <c>hl.*</c> would collide with the compiler's. But a game may define its
    /// own class inside one of those packages — this one defines <c>haxe.Event</c> and
    /// <c>haxe.EventLoop</c>, and skipping them left <c>Type not found : haxe.Event</c>
    /// in five files, including one of WSConnection's own dependencies.
    ///
    /// The exclusion list is the right shape: the package rule stays as the cheap
    /// default, and only the types actually known to collide are removed.
    /// </remarks>
    private static readonly IReadOnlySet<string> GameTypesInStdPackages = new HashSet<string>(StringComparer.Ordinal)
    {
        "haxe.Event", "haxe.EventLoop",
    };

    /// <summary>
    /// Whether a type in a skipped package is one the game itself defines, and which
    /// therefore has to be emitted despite the package.
    /// </summary>
    public static bool IsGameTypeInStdPackage(string qualifiedName) =>
        GameTypesInStdPackages.Contains(qualifiedName);

    private static string? OpaqueHandle(string name) =>
        name.StartsWith("hl_", StringComparison.Ordinal) ? $"hl.Abstract<\"{name}\">" : null;

    /// <summary>
    /// A HashLink runtime type as the Haxe type the compiler expects. Most keep their
    /// package; the array wrappers do not, because in Haxe they are not distinct
    /// types at all.
    /// </summary>
    private static string HaxeHlType(
        string name, int depth, TypeScope? scope)
    {
        switch (name)
        {
            case "hl.types.ArrayObj": return "Array<Dynamic>";
            case "hl.types.ArrayString": return "Array<String>";
            case "hl.types.ArrayBytes": return HaxeHlType("hl.Bytes", depth, scope);
            case "hl.types.ArrayInt": return "Array<Int>";
            case "hl.types.ArrayFloat": return "Array<Float>";
            case "hl.types.EnumAllocator": return "hl.types.EnumAllocator";

            // Its own internals, not something a caller can spell.
            case "hl.types.ArrayObjIterator": return "hl.types.ArrayDynIterator";
            case "hl.types.BytesIterator_hl_UI8": return "hl.types.BytesIterator_Int";
            case "hl.types.BytesIterator_hl_UI16": return "hl.types.BytesIterator_Int";
            case "hl.types.BytesIterator_hl_F32": return "hl.types.BytesIterator_Float";
            case "hl.types.BytesIterator_hl_I64": return "hl.types.BytesIterator_Int";
            case "hl.types.BytesIterator_hl_GUID": return "hl.types.BytesIterator_Int";
        }

        // Every ArrayBytes variant is hl.Bytes under another spelling.
        if (name.StartsWith("hl.types.ArrayBytes", StringComparison.Ordinal))
            return "hl.Bytes";

        // HashLink's bare dynamic object. It has no Haxe counterpart of its own; `Dynamic`
        // is what a value of that shape is spelled as wherever Haxe accepts one.
        if (name is "dynobj") return "Dynamic";

        // The bytecode's `hl.Class` - the runtime type of a value - is `hl.Type` in
        // Haxe. The names do not correspond by accident: hl.Type is what Type.typeof
        // returns, which is what a `hl.Class` slot holds. No `hl.Class` exists.
        if (name is "hl.Class") return "hl.Type";

        // A couple of compiler internals whose Haxe spelling has a real type.
        if (name is "hl.Alloc" or "Alloc") return "haxe.ds.ArrayAllocator";
        if (name.EndsWith("StringMap", StringComparison.Ordinal)) return "haxe.ds.StringMap<String>";

        // The HashLink C ABI's own handle types - `hl_int64_map`, `hl_mutex`,
        // `hl_socket` - have no spelling in Haxe's standard library at all: `hl`
        // keeps them behind its own declarations. An opaque handle over the runtime
        // name is the one form that compiles, and it is what the emitter already
        // does for a real abstract type.
        if (OpaqueHandle(name) is string handle) return handle;

        // `hl` is skipped from emission, so its types are referenced, not declared,
        // and need the qualifier that finds them in the standard library.
        return name.StartsWith("hl.", StringComparison.Ordinal)
            ? name
            : TypeReference(name);
    }

    /// <summary>
    /// Caps an identifier's length. Haxe mangles anonymous types by concatenating
    /// their whole signature - a closure-heavy one runs to several hundred
    /// characters - and Haxe requires the file name to match the type, so an
    /// unbounded name cannot even be written to disk.
    /// </summary>
    private const int MaxNameLength = 120;

    /// <summary>
    /// A name within the length bound, keeping the leading part readable and a hash
    /// of the whole so two long names that share a prefix stay distinct.
    /// </summary>
    private static string BoundIdentifier(string name)
    {
        if (name.Length <= MaxNameLength) return name;

        uint hash = 2166136261;
        foreach (char c in name) hash = (hash ^ c) * 16777619;

        return name[..(MaxNameLength - 9)] + "_" + hash.ToString("x8");
    }

    /// <summary>
    /// Haxe requires a type name to start uppercase, and the compiler mangles some
    /// internal ones to lowercase - <c>dx_resource</c>. Declaration and reference go
    /// through the same transform, so the two cannot disagree.
    /// </summary>
    private static string UpperInitial(string simple) =>
        simple.Length == 0 || char.IsUpper(simple[0])
            ? simple
            : char.ToUpperInvariant(simple[0]) + simple[1..];

    public static string HaxeTypeName(string qualifiedName) =>
        UpperInitial(BoundIdentifier(SimpleName(qualifiedName).TrimStart('$')));

    /// <summary>
    /// The name for a function the bytecode does not name. Derived from the findex
    /// so it is stable across runs and distinct from every other, which is the point:
    /// emitted as a bare <c>null</c>, every anonymous function became the same value
    /// and two different closures became indistinguishable.
    /// </summary>
    public static string AnonymousFunctionName(int findex) => $"closure_{findex}";

    /// <summary>
    /// Whether a rendered type names type parameters. Haxe's two-argument
    /// <c>cast(e, T)</c> rejects those - "Cast type parameters must be Dynamic" -
    /// so a caller has to fall back to the unary form.
    /// </summary>
    public static bool IsGenericTypeText(string typeText) =>
        typeText.Contains('<', StringComparison.Ordinal);

    /// <summary>
    /// A type name as it must be written where it is *referenced*. Haxe has no
    /// implicit imports, so a reference to a type in another package carries that
    /// package or it does not resolve at all. The bytecode already qualifies these
    /// - <c>haxe.io.Bytes</c>, <c>hxbit.NetworkHost</c> - so the qualifier is kept
    /// rather than reduced to a bare name.
    /// </summary>
    public static string TypeReference(string qualifiedName)
    {
        string name = qualifiedName;

        // `haxe.ds`'s maps are generic in Haxe 4 and a bare name is a type error,
        // not an unresolved one, so it needs an argument. The key type is not in
        // the bytecode for a StringMap; Dynamic is the type that never constrains
        // the use site.
        // HashLink's bare dynamic object has no Haxe counterpart; `Dynamic` is what a
        // value of that shape is spelled as wherever Haxe accepts one.
        if (name is "dynobj") return "Dynamic";

        if (name is "haxe.ds.StringMap") return "haxe.ds.StringMap<String>";
        if (name is "haxe.ds.IntMap" or "haxe.ds.ObjectMap") return name + "<Dynamic>";

        return name.Contains('.')
            ? string.Join('.', PackageSegments(name)) + "." + HaxeTypeName(name)
            : HaxeTypeName(name);
    }

    /// <summary>
    /// A static member path as it must be written where it is *called*:
    /// <c>haxe.crypto.Base64.decode</c>, not <c>haxe_crypto_Base64__decode</c>.
    /// Sanitizing the whole string would replace the dots that make it a path and
    /// leave a name that resolves to nothing. Only the last segment needs reducing
    /// to an identifier; the package in front of it is a path, kept as one.
    /// </summary>
    /// <summary>
    /// Where a HashLink <c>std.*</c> builtin lives in Haxe. The underscore is a
    /// HashLink naming convention carrying no meaning in Haxe source, so
    /// <c>std.math_sqrt</c> is <c>Math.sqrt</c>, not a member of <c>Std</c>.
    /// </summary>
    private static string StdMember(string member) => member switch
    {
        _ when member.StartsWith("math_", StringComparison.Ordinal) =>
            "Math." + Identifier(member[5..]),
        _ when member == "string_compare" => "StringTools.compare",
        _ when member.StartsWith("string_", StringComparison.Ordinal) =>
            "StringTools." + Identifier(member[7..]),
        _ when member.StartsWith("parse_", StringComparison.Ordinal) =>
            "Std." + Identifier(member[6..]),
        _ when member == "alloc_bytes" => "haxe.io.Bytes.alloc",
        "itos" or "itos_int" => "Std.string",

        // HashLink's clock lives on `Sys`, not on `Std`, and it is spelled
        // `sys_time` for the C ABI and `time` in Haxe. Falling through to the
        // default wrote `Std.sys_time()`, which compiles nowhere - 258 sites, and
        // the first error in `Const.get_appTime`.
        "sys_time" => "Sys.time",
        "gc_major" => "Gc.stats",

        // A default argument the C ABI does not carry. Haxe's is
        // `Sys.getEnv(v)` with no fallback, and the emitted call always passes
        // both arguments anyway, so the spelling only has to be valid.
        "sys_getenv" => "Sys.getEnv",

        _ => "Std." + Identifier(member),
    };

    public static string MemberPath(string qualifiedMember)
    {
        int dot = qualifiedMember.LastIndexOf('.');
        if (dot < 0) return Identifier(qualifiedMember);

        // HashLink's built-in `std` namespace is not a Haxe package at all, and its
        // members spell sub-namespaces with an underscore - `std.math_sqrt`, not
        // `std.math.sqrt`. Capitalizing the first segment gives `Std.math_sqrt`,
        // naming a package Haxe does not have. The targets are where Haxe actually
        // keeps each one.
        if (qualifiedMember.StartsWith("std.", StringComparison.Ordinal))
            return StdMember(qualifiedMember[4..]);

        string owner = qualifiedMember[..dot];
        string member = qualifiedMember[(dot + 1)..];

        // The package is everything before the *type*, so drop two segments, not
        // one: `haxe.io.Bytes.toHex` is the Bytes class in haxe.io, and stopping at
        // `Bytes` would emit `haxe.io.toHex`, a package with no such member. The
        // segments are normalized in place rather than through PackageSegments,
        // which takes a qualified name and strips the type off it again.
        int typeDot = owner.LastIndexOf('.');
        string package = typeDot < 0
            ? ""
            : string.Join('.', owner[..typeDot].Split('.').Select(BoundIdentifier).Select(LowerInitial));

        // The type goes through Identifier as well: HaxeTypeName only capitalizes,
        // so a HashLink name carrying linker punctuation would survive it verbatim.
        string type = UpperInitial(Identifier(typeDot < 0 ? owner : owner[(typeDot + 1)..]));

        return (package.Length > 0 ? package + "." : "") + type + "." + Identifier(member);
    }

    /// <summary>
    /// A stable, usable stand-in for a recursive shape. Hashlink gives an anonymous
    /// virtual type no name to fall back on, so one is derived from its fields -
    /// two different shapes must not collide, and the same shape must always get
    /// the same name or the output refers to types it never declares.
    /// </summary>
    
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "any", "array", "as", "asm", "break", "case", "cast", "catch", "class",
        "continue", "default", "do", "dynamic", "else", "enum", "extern", "extends", "false",
        "final", "for", "function", "if", "implements", "import", "in", "inline", "interface",
        "is", "macro", "never", "new", "null", "package", "private", "public", "return",
        "static", "super", "switch", "this", "throw", "true", "try", "typedef", "untyped",
        "using", "var", "while", "trace", "with",
    };

    /// <summary>Output path for a qualified type name, using '/' separators.</summary>
    public static string PathFor(string qualifiedName) =>
        string.Join('/', PackageSegments(qualifiedName)) is var segments && segments.Length == 0
            ? HaxeTypeName(qualifiedName) + ".hx"
            : segments + "/" + HaxeTypeName(qualifiedName) + ".hx";

    /// <summary>
    /// The package of a name as bounded path segments. The declaration and the file
    /// path have to agree exactly, or Haxe will not resolve one to the other.
    /// </summary>
    private static string[] PackageSegments(string qualifiedName)
    {
        string pkg = PackageOf(qualifiedName);
        return pkg.Length == 0
            ? []
            : pkg.Split('.').Select(BoundIdentifier).Select(LowerInitial).ToArray();
    }

    /// <summary>
    /// Haxe requires a package's first character to be lowercase, and mangles an
    /// internal one to an underscore-prefixed capital - <c>_Data</c>, <c>_Xml</c> -
    /// which is exactly what the compiler then rejects. The underscore stays: Haxe
    /// accepts <c>_data</c>, only the capital after it is the problem.
    /// </summary>
    private static string LowerInitial(string segment)
    {
        int start = segment.Length > 0 && segment[0] == '_' ? 1 : 0;
        return start == 0 || start >= segment.Length
            ? segment
            : segment[..start] + char.ToLowerInvariant(segment[start]) + segment[(start + 1)..];
    }

    /// <summary>
    /// Haxe requires a package's first character to be lowercase, and mangles
    /// internal ones to an underscore-prefixed capital - <c>_Data</c>, <c>_Xml</c> -
    /// which is exactly what the compiler then rejects.
    /// </summary>

    /// <summary>The package of a name as it is declared in source.</summary>
    public static string PackageDeclaration(string qualifiedName) =>
        string.Join('.', PackageSegments(qualifiedName));
}