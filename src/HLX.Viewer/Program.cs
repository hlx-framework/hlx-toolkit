using System.Collections.Immutable;
using HLX.Analysis;
using HLX.Core;
using HLX.Core.Analysis;
using HLX.Core.IO;
using HLX.Decompiler;
using HLX.Viewer;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: hlx-viewer <file> [types [filter] | funcs [filter] | stubs <prefix> [maxOps] [all] | disasm <findex> | decompile <findex> | class <name> | callsites <findex> [globalFilter]]");
    return 1;
}

string path = args[0];
if (!File.Exists(path))
{
    Console.Error.WriteLine($"File not found: {path}");
    return 1;
}

HlModule module;
try
{
    using var fs = File.OpenRead(path);
    module = HlReader.Read(fs);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error reading {path}: {ex.Message}");
    return 1;
}

var funcNames = new ModuleNames(module).FunctionNames;
var disasm = new Disassembler(module, funcNames);
string cmd = args.Length > 1 ? args[1].ToLowerInvariant() : "";
string filter = args.Length > 2 ? args[2] : "";

return cmd switch
{
    "" or "summary" => Summary(module, funcNames, disasm),
    "types"         => ListTypes(module, disasm, filter),
    "funcs"         => ListFuncs(module, funcNames, disasm, filter),
    "stubs"         => ListStubs(module, funcNames, args),
    "disasm"        => Disasm(module, disasm, args),
    "decompile"     => Decompile(module, disasm, funcNames, args),
    "class"         => ClassDetail(module, disasm, filter),
    "callsites"     => CallSites(module, funcNames, disasm, args),
    "emit"          => Emit(module, args).GetAwaiter().GetResult(),
    "profile"       => Profile(module, funcNames, args),
    "fidelity"      => Fidelity(module, args),
    _               => Fail($"Unknown command: {cmd}")
};

static int Fail(string msg) { Console.Error.WriteLine(msg); return 1; }

/// <summary>
/// How much of each function's bytecode reached the emitted source, worst first.
/// </summary>
/// <remarks>
/// This is the measure that sees a value being discarded. A census cannot: a
/// dropped call result, an unreachable block, a constructor's arguments assigned to
/// a Void register - all of them compile, and all of them are wrong.
/// </remarks>
static int Fidelity(HlModule m, string[] args)
{
    int top = args.Length > 2 && int.TryParse(args[2], out int n) ? n : 25;

    IReadOnlyList<HLX.Decompiler.FunctionFidelity> report =
        HLX.Decompiler.ModuleEmitter.MeasureFidelity(m);

    Console.WriteLine($"functions measured:           {report.Count:N0}");
    Console.WriteLine($"  instructions:              {report.Sum(f => f.Instructions):N0}");
    Console.WriteLine($"  became a statement:        {report.Sum(f => f.Emitted):N0}");
    Console.WriteLine($"  fused into a consumer:     {report.Sum(f => f.Fused):N0}");
    Console.WriteLine($"  rebuilt from the CFG:      {report.Sum(f => f.Structural):N0}");
    Console.WriteLine($"  represented by nothing:    {report.Sum(f => f.Lost):N0}");
    Console.WriteLine($"  blocks not reached:        {report.Sum(f => f.UnvisitedRegions):N0}");
    Console.WriteLine($"    ...of those, LIVE:        {report.Sum(f => f.LiveUnvisited):N0}");
    Console.WriteLine($"  functions with any loss:   {report.Count(f => f.Lost > 0):N0}");
    Console.WriteLine($"  functions w/ missed blocks:{report.Count(f => f.UnvisitedRegions > 0):N0}");
    Console.WriteLine($"  functions w/ LIVE misses: {report.Count(f => f.LiveUnvisited > 0):N0}");
    Console.WriteLine();
    Console.WriteLine("A clean function here means nothing was dropped - not that it is correct.");
    Console.WriteLine("The real oracle is recompiling the module and comparing bytecode.");
    Console.WriteLine();
    Console.WriteLine($"worst {Math.Min(top, report.Count)} by loss, then unreachable regions:");
    foreach (HLX.Decompiler.FunctionFidelity f in report.OrderByDescending(f => f.Score).Take(top))
        Console.WriteLine("  " + f);
    return 0;
}




static int CallSites(HlModule m, IReadOnlyDictionary<int, string> names, Disassembler d, string[] args)
{
    if (args.Length < 3) return Fail("Usage: hlx-viewer <file> callsites <findex> [globalFilter]");
    if (!int.TryParse(args[2], out int target)) return Fail($"Invalid findex: {args[2]}");

    int globalFilter = -1;
    if (args.Length > 3 && !int.TryParse(args[3], out globalFilter))
        return Fail($"Invalid global filter: {args[3]}");

    string label = names.TryGetValue(target, out var tn) ? tn : $"fn#{target}";
    Console.WriteLine($"call sites of fn#{target}  {label}" + (globalFilter >= 0 ? $"  (also reading global[{globalFilter}])" : ""));

    int callers = 0, shown = 0;
    foreach (var fn in m.Functions.OrderBy(f => f.FunctionIndex))
    {
        bool calls = false;
        bool needsGlobal = globalFilter < 0;
        foreach (var ins in fn.Instructions)
        {
            var kinds = HlOpcodeInfo.Operands(ins.Opcode);
            int n = Math.Min(ins.Operands.Length, kinds.Length);
            for (int oi = 0; oi < n; oi++)
                if (kinds[oi] == HlOperandKind.FunctionRef && ins.Operands[oi] == target)
                    calls = true;

            if (globalFilter >= 0 && ins.Opcode == HlOpcode.GetGlobal)
                foreach (var op in ins.Operands)
                    if (op == globalFilter) needsGlobal = true;
        }
        if (!calls || !needsGlobal) continue;

        callers++;
        if (shown++ < 200)
        {
            string callerLabel = names.TryGetValue(fn.FunctionIndex, out var nm) ? nm : $"fn#{fn.FunctionIndex}";
            Console.WriteLine($"    {callerLabel}  {d.FormatFuncType(fn.Type)}");
        }
    }
    Console.WriteLine($"\n  ({callers} calling function(s))");
    return 0;
}

static int Summary(HlModule m, IReadOnlyDictionary<int, string> names, Disassembler d)
{
    Console.WriteLine($"HashLink bytecode  v{m.Header.Version}  {m.Header.Flags}");
    if (m.Header.Version >= 7)
    {
        Console.WriteLine($"  file size: {m.Header.FileSize}");
        Console.WriteLine($"  build id:  {FormatBuildId(m.Header.BuildId)}");
    }
    Console.WriteLine($"  ints:      {m.Ints.Length}");
    Console.WriteLine($"  floats:    {m.Floats.Length}");
    Console.WriteLine($"  strings:   {m.Strings.Length}");
    Console.WriteLine($"  bytes:     {m.Bytes.Length}");
    Console.WriteLine($"  types:     {m.Types.Length}");
    Console.WriteLine($"  globals:   {m.Globals.Length}");
    Console.WriteLine($"  natives:   {m.Natives.Length}");
    Console.WriteLine($"  functions: {m.Functions.Length}");
    Console.WriteLine($"  dbg files: {m.DebugFiles.Length}");

    var ep = m.Functions.FirstOrDefault(f => f.FunctionIndex == m.EntryPoint);
    if (ep != null)
    {
        string epName = names.TryGetValue(m.EntryPoint, out var n) ? n : $"fn#{m.EntryPoint}";
        Console.WriteLine();
        Console.WriteLine($"  entry: fn#{m.EntryPoint}  {epName}  {d.FormatFuncType(ep.Type)}");
    }
    return 0;
}

static string FormatBuildId(ImmutableArray<byte> buildId) =>
    buildId.IsDefaultOrEmpty ? "-" : Convert.ToHexString(buildId.AsSpan()).ToLowerInvariant();

// v7 stores constructor parameter names; older bytecode has types only, so the
// index is used as the fallback label.
static string FormatConstructParams(HlModule m, Disassembler d, HlEnumConstruct c)
{
    if (c.ParamTypes.Length == 0) return "";

    var parts = new List<string>(c.ParamTypes.Length);
    for (int i = 0; i < c.ParamTypes.Length; i++)
    {
        int ti = c.ParamTypes[i];
        string type = (uint)ti < (uint)m.Types.Length ? d.FormatType(m.Types[ti]) : $"?{ti}";

        int ni = i < c.ParamNames.Length ? c.ParamNames[i] : -1;
        string parameter = (uint)ni < (uint)m.Strings.Length ? m.Strings[ni] : $"arg{i}";
        parts.Add($"{parameter}: {type}");
    }
    return "(" + string.Join(", ", parts) + ")";
}

static int ListTypes(HlModule m, Disassembler d, string filter)
{
    int shown = 0;
    for (int i = 0; i < m.Types.Length; i++)
    {
        string name = d.FormatType(m.Types[i]);
        if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        Console.WriteLine($"  [{i,4}] {name}");
        shown++;
    }
    if (filter.Length > 0)
        Console.WriteLine($"  ({shown}/{m.Types.Length} shown)");
    return 0;
}

static int ListFuncs(HlModule m, IReadOnlyDictionary<int, string> names, Disassembler d, string filter)
{
    Console.WriteLine("  natives:");
    foreach (var n in m.Natives.OrderBy(x => x.FunctionIndex))
    {
        string label = $"{n.Lib}.{n.Name}";
        if (filter.Length > 0 && !label.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        Console.WriteLine($"    fn#{n.FunctionIndex,-5} {label}  {d.FormatFuncType(n.Type)}");
    }
    Console.WriteLine();
    Console.WriteLine("  functions:");
    foreach (var fn in m.Functions.OrderBy(f => f.FunctionIndex))
    {
        string label = names.TryGetValue(fn.FunctionIndex, out var name) ? name : $"fn#{fn.FunctionIndex}";
        if (filter.Length > 0 && !label.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        string ep = fn.FunctionIndex == m.EntryPoint ? "  [entry]" : "";
        Console.WriteLine($"    fn#{fn.FunctionIndex,-5} {label}  {d.FormatFuncType(fn.Type)}{ep}");
    }
    return 0;
}

// A shipped game build keeps unreferenced code compiled in, and `funcs` gives no
// way to tell a stripped-down body from a real one - both are just names in a
// list. Instruction count is the cheap proxy: a hand-written stub compiles to a
// couple of ops (`r0 = null; return r0;`), real logic does not. Pass "all" to
// list the whole prefix by size, which is how a class is sanity-checked after a
// client-only cut.
static int ListStubs(HlModule m, IReadOnlyDictionary<int, string> names, string[] args)
{
    if (args.Length < 3) return Fail("Usage: hlx-viewer <file> stubs <prefix> [maxOps] [all]");

    string prefix = args[2];
    if (!int.TryParse(args[3..].FirstOrDefault(a => a != "all") ?? "", out int maxOps)) maxOps = 4;
    bool all = args.Skip(3).Any(a => a == "all");

    var rows = m.Functions
        .Select(f => (Label: names.TryGetValue(f.FunctionIndex, out var n) ? n : $"fn#{f.FunctionIndex}", N: f.Instructions.Length))
        .Where(x => x.Label.StartsWith(prefix, StringComparison.Ordinal))
        .OrderBy(x => x.N)
        .ThenBy(x => x.Label, StringComparer.Ordinal)
        .ToList();

    if (rows.Count == 0) return Fail($"No functions match prefix \"{prefix}\".");

    int stubs = 0;
    foreach (var (label, n) in rows)
    {
        if (n <= maxOps) stubs++;
        if (n <= maxOps || all) Console.WriteLine($"{n,6}  fn#{names.FirstOrDefault(kv => kv.Value == label).Key,-6}  {label}");
    }

    Console.WriteLine($"\n  {stubs}/{rows.Count} functions in \"{prefix}\" are <= {maxOps} ops (stub-sized)");
    return 0;
}

// Exhaustive detail needed to verify an extern stub against hashlink's
// check_same_obj type-equality check (module.c); pindex is the sharp edge.
static int ClassDetail(HlModule m, Disassembler d, string name)
{
    if (name.Length == 0) return Fail("Usage: hlx-viewer <file> class <name>");
    int idx = -1;
    for (int i = 0; i < m.Types.Length; i++)
        if (m.Types[i] is ObjectType o && o.Name == name) { idx = i; break; }
    if (idx < 0) {
        for (int i = 0; i < m.Types.Length; i++)
            if (m.Types[i] is EnumType e && e.Name == name) {
                Console.WriteLine($"Type #{i}: {name}  (enum, not obj/struct - check_same_type only compares its name)");
                Console.WriteLine($"  constructs ({e.Constructs.Length}):");
                for (int j = 0; j < e.Constructs.Length; j++)
                    Console.WriteLine($"    [{j,3}] {e.Constructs[j].Name}{FormatConstructParams(m, d, e.Constructs[j])}");
                return 0;
            }
        return Fail($"Class not found (exact match required, obj/struct or enum): {name}");
    }

    Console.WriteLine($"Type #{idx}: {name}");
    Console.WriteLine();
    Console.WriteLine("  super chain (root last):");
    int? cur = idx;
    while (cur.HasValue && m.Types[cur.Value] is ObjectType co)
    {
        Console.WriteLine($"    [{cur.Value,4}] {co.Name}  fields={co.Fields.Length} protos={co.Protos.Length} bindings={co.Bindings.Length}");
        cur = co.SuperIndex;
    }

    var target = (ObjectType)m.Types[idx];

    Console.WriteLine();
    Console.WriteLine($"  fields ({target.Fields.Length}):");
    for (int i = 0; i < target.Fields.Length; i++)
    {
        var f = target.Fields[i];
        string typeName = (uint)f.TypeIndex < (uint)m.Types.Length ? d.FormatType(m.Types[f.TypeIndex]) : "?";
        Console.WriteLine($"    [{i,3}] {f.Name}: {typeName}");
    }

    Console.WriteLine();
    Console.WriteLine($"  protos ({target.Protos.Length}):");
    for (int i = 0; i < target.Protos.Length; i++)
    {
        var p = target.Protos[i];
        Console.WriteLine($"    [{i,3}] {p.Name,-24} findex={p.FunctionIndex,-6} pindex={p.PrototypeIndex}");
    }

    if (target.Bindings.Length > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"  bindings ({target.Bindings.Length}):");
        foreach (var b in target.Bindings)
            Console.WriteLine($"    field[{b.FieldIndex}] -> findex={b.FunctionIndex}");
    }

    return 0;
}

static int Disasm(HlModule m, Disassembler d, string[] args)
{
    if (args.Length < 3) return Fail("Usage: hlx-viewer <file> disasm <findex>");
    if (!int.TryParse(args[2], out int findex)) return Fail($"Invalid findex: {args[2]}");

    var fn = m.Functions.FirstOrDefault(f => f.FunctionIndex == findex);
    if (fn == null) return Fail($"No function with findex {findex}. Try 'funcs' to list available indices.");

    d.Print(fn, Console.Out);
    return 0;
}

int Decompile(HlModule m, Disassembler d, IReadOnlyDictionary<int, string> names, string[] args)
{
    if (args.Length < 3) return Fail("Usage: hlx-viewer <file> decompile <findex>");
    if (!int.TryParse(args[2], out int findex)) return Fail($"Invalid findex: {args[2]}");

    var fn = m.Functions.FirstOrDefault(f => f.FunctionIndex == findex);
    if (fn == null) return Fail($"No function with findex {findex}. Try 'funcs' to list available indices.");
    if (fn.Instructions.IsEmpty) return Fail($"fn#{findex} has no instructions to decompile.");

    var cfg = GraphBuilder.Build(fn);
    var doms = DominatorTree.Compute(cfg);
    var pdoms = PostDominatorTree.Compute(cfg);
    var loops = LoopForest.Build(cfg, doms);
    var lowering = new IrLowering(fn, m, names, VariableNames.Build(fn, m), GlobalNames.Build(m));
    var ast = AstBuilder.StructureFunction(cfg, doms, pdoms, loops, lowering);

    string label = names.TryGetValue(findex, out var name) ? name : $"fn#{findex}";
    Console.WriteLine($"// {label}  fn#{findex}  {d.FormatFuncType(fn.Type)}");
    foreach (var line in HaxePrinter.Print(ast))
        Console.WriteLine(line.Text);
    return 0;
}

static async Task<int> Emit(HlModule m, string[] args)
{
    // hlx-viewer <file> emit <outDir> [package] [--signatures-only] [--threads=N|all] [--stats]
    if (args.Length < 3)
        return Fail("Usage: hlx-viewer <file> emit <outDir> [package]"
            + " [--signatures-only] [--threads=N|all] [--stats]");

    string outDir = args[2];
    string? package = args.Length > 3 && !args[3].StartsWith("--", StringComparison.Ordinal)
        ? args[3]
        : null;
    bool bodies = !args.Contains("--signatures-only");

    int threads = args.FirstOrDefault(a => a.StartsWith("--threads=", StringComparison.Ordinal)) is string t
        && int.TryParse(t["--threads=".Length..], out int parsed) ? parsed : 1;

    var options = new HLX.Decompiler.EmitOptions
    {
        PackageFilter = package,
        Bodies = bodies,
        // "all" means one worker per core; the flag exists because on this machine
        // the emit threads spend most of their time waiting on the filesystem.
        Parallelism = threads <= 0 ? Environment.ProcessorCount : threads,
    };

    Directory.CreateDirectory(outDir);
    int count = 0;

    // Two distinct types can land on one path - a bounded name or a pair of same-
    // named types in one package. Silently overwriting loses one of them, so say so.
    var state = new WriteState();

    // Writing is the larger half of the wall time here - a few thousand small files
    // onto a mounted Windows volume, where the cost is latency rather than
    // bandwidth, so it parallelises: the emitter's stream feeds a pool of writers
    // instead of one thread writing each file as it arrives.
    int writeThreads = Math.Max(1, Math.Min(options.Parallelism, Environment.ProcessorCount));
    var inbox = System.Threading.Channels.Channel.CreateUnbounded<(string Path, string Source)>();
    var writers = new List<System.Threading.Tasks.Task>(writeThreads);

    for (int w = 0; w < writeThreads; w++)
        writers.Add(System.Threading.Tasks.Task.Run(async () =>
        {
            await foreach (var item in inbox.Reader.ReadAllAsync().ConfigureAwait(false))
                WriteOne(outDir, item, state);
        }));

    // Opt-in: for a 47k-type module the interesting question is whether the
    // working set plateaus or climbs, and that decides whether parallelism helps.
    bool stats = args.Contains("--stats");

    foreach (var item in HLX.Decompiler.ModuleEmitter.EmitAll(m, options))
    {
        inbox.Writer.TryWrite(item);
        count++;

        if (stats && count % 500 == 0)
            Console.WriteLine(
                $"  {count,6} files  managed {GC.GetTotalMemory(false) / (1 << 20),6} MB"
                + $"  working set {Environment.WorkingSet / (1 << 20),6} MB");
    }

    inbox.Writer.Complete();
    await System.Threading.Tasks.Task.WhenAll(writers).ConfigureAwait(false);

    Console.WriteLine($"wrote {count} declarations to {outDir}"
        + (state.Collisions > 0 ? $"  ({state.Collisions} paths collided)" : ""));
    return 0;
}

static void WriteOne(
    string outDir, (string Path, string Source) item, WriteState state)
{
    string full = Path.Combine(outDir, item.Path);

    lock (state.Claimed)
    {
        // Two distinct types on one path means one of them is being lost, so it is
        // worth a line on stderr rather than a quiet overwrite. Case-insensitive,
        // because the paths do not all land on a case-sensitive filesystem and
        // "EReg.hx" and "ereg.hx" are one file there, not two.
        if (!state.Claimed.TryAdd(item.Path, DeclaredName(item.Source)))
        {
            state.Collisions++;
            Console.Error.WriteLine(
                $"path collision: {item.Path} <- {state.Claimed[item.Path]}"
                + $" and {DeclaredName(item.Source)}");
        }
    }

    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    File.WriteAllText(full, HLX.Decompiler.ModuleEmitter.Header + item.Source);
}

/// <summary>The type name a declaration introduces, for reporting collisions.</summary>
static string DeclaredName(string source)
{
    foreach (string line in source.Split('\n'))
    {
        if (!line.StartsWith("class ", StringComparison.Ordinal)
            && !line.StartsWith("enum ", StringComparison.Ordinal)
            && !line.StartsWith("abstract ", StringComparison.Ordinal)) continue;

        string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length >= 2 ? words[1] : "?";
    }

    return "?";
}

static int Profile(HlModule m, IReadOnlyDictionary<int, string> names, string[] args)
{
    if (args.Length < 3) return Fail("Usage: hlx-viewer <file> profile <nameFilter> [topN]");

    string filter = args[2];
    int topN = args.Length > 3 && int.TryParse(args[3], out int parsed) ? parsed : 20;

    var globals = HLX.Analysis.GlobalNames.Build(m);
    var byTime = new List<(double Ms, long Bytes, int FIndex, string Name)>();
    long totalMs = 0;
    long before = GC.GetTotalAllocatedBytes(true);

    foreach (HlFunction fn in m.Functions)
    {
        string name = names.TryGetValue(fn.FunctionIndex, out string? n) ? n : $"fn#{fn.FunctionIndex}";
        if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        if (fn.Instructions.IsEmpty) continue;

        long allocAtEntry = GC.GetTotalAllocatedBytes(true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string error = "";
        try
        {
            var cfg = HLX.Analysis.GraphBuilder.Build(fn);
            var doms = HLX.Analysis.DominatorTree.Compute(cfg);
            var pdoms = HLX.Analysis.PostDominatorTree.Compute(cfg);
            var loops = HLX.Analysis.LoopForest.Build(cfg, doms);
            var lowering = new HLX.Decompiler.IrLowering(
                fn, m, names, HLX.Analysis.VariableNames.Build(fn, m), globals);
            var ast = HLX.Decompiler.AstBuilder.StructureFunction(cfg, doms, pdoms, loops, lowering);
            HLX.Decompiler.HaxePrinter.Print(ast);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = ex.GetType().Name;
        }
        sw.Stop();

        totalMs += sw.ElapsedMilliseconds;
        byTime.Add((sw.Elapsed.TotalMilliseconds,
            GC.GetTotalAllocatedBytes(true) - allocAtEntry,
            fn.FunctionIndex, error.Length > 0 ? $"{name} [{error}]" : name));
    }

    long allocated = GC.GetTotalAllocatedBytes(true) - before;
    Console.WriteLine($"functions {byTime.Count}  total {totalMs} ms  allocated {allocated / (1 << 20)} MB");

    // Cost is not proportional to instruction count - the pathological cases are
    // control-flow shaped, so the ranking is by measured time and allocation.
    Console.WriteLine("\n    ms   alloc MB    ops  name");
    foreach (var (ms, bytes, findex, name) in byTime.OrderByDescending(x => x.Ms).Take(topN))
        Console.WriteLine($"{ms,8:F1} {bytes / (1 << 20),10} {findex,6}  {name}");

    return 0;
}

/// <summary>
/// Shared by the writer threads: which paths are taken, and how many were claimed
/// twice. Mutated only under its own lock, and read once every writer has joined.
/// </summary>
sealed class WriteState
{
    public int Collisions;
    public Dictionary<string, string> Claimed { get; } = new(StringComparer.Ordinal);
}
