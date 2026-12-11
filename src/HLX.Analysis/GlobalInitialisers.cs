namespace HLX.Analysis;

using System.Collections.Immutable;
using HLX.Core;

/// <summary>The value the module's init function stores into a global slot.</summary>
public sealed record GlobalInitialiser(GlobalInitialiserKind Value, string Text);

public enum GlobalInitialiserKind { Class, EnumConst, Str, Int, Float, Bool, Null }

/// <summary>
/// Recovers the initial values of a module's globals by constant-evaluating its
/// init function.
/// </summary>
/// <remarks>
/// <para>
/// Haxe compiles every module-level <c>var</c> into a global slot and fills it from a
/// synthetic entry point, <c>fun$init</c> - 124,031 instructions and 1,694 stores in
/// this game. The values are not lost; they are ordinary bytecode nobody had
/// followed.
/// </para>
/// <para>
/// Two shapes carry almost all of them:
/// </para>
/// <code>
/// // a class reference
/// Type r1,$Foo  Type r2,Foo  String r3,"pkg.Foo"
/// Call3 r4,Type::initClass,r1,r2,r3  SafeCast r5,r4  SetGlobal g,r5
///
/// // an enum constant. The array lives inside Type::initEnum, so GetArray cannot be
/// // evaluated - but the very next instruction names what was just stored.
/// Call2 r19,Type::initEnum,$Foo,Foo  Field r20,r19,field[6]
/// Int r5,0  GetArray r39,r20,r5  SafeCast r6,r39
/// SetGlobal g,r6  SetField r4,field[K],r6
/// </code>
/// <para>
/// That pairing is the trick for enums: <c>SetField</c> names the constant the
/// global just received, and the companion's slot <c>K</c> is that constructor.
/// For abstract types the slot lives on a parent, so the lookup walks the super
/// chain base-first - the direction every other slot lookup uses, and the one whose
/// reversal once cost the whole tree its inherited fields.
/// </para>
/// <para>
/// Nothing is guessed. A register this evaluator cannot model becomes unknown and
/// poisons whatever derives from it, so a slot with no recovered value keeps its
/// honest placeholder rather than a plausible-looking one.
/// </para>
/// </remarks>
public sealed class GlobalInitialisers
{
    private readonly IReadOnlyDictionary<int, GlobalInitialiser> _globals;
    private readonly IReadOnlyDictionary<(string Companion, int Field), GlobalInitialiser> _statics;

    private GlobalInitialisers(
        IReadOnlyDictionary<int, GlobalInitialiser> globals,
        IReadOnlyDictionary<(string Companion, int Field), GlobalInitialiser> statics,
        IReadOnlyDictionary<(string Companion, int Field), string> staticNames)
    {
        _globals = globals;
        _statics = statics;
        _staticNames = staticNames;
    }

    /// <summary>The value stored into a global slot, or null when unknown.</summary>
    public GlobalInitialiser? ValueAt(int slot) =>
        _globals.TryGetValue(slot, out GlobalInitialiser? v) ? v : null;

    /// <summary>The initial value of a companion's static field, or null.</summary>
    public GlobalInitialiser? StaticAt(string companion, int field) =>
        _statics.TryGetValue((companion, field), out GlobalInitialiser? v) ? v : null;

    public int Recovered => _globals.Count + _statics.Count;

    /// <summary>Recovered static fields, for tests and diagnostics.</summary>
    public int StaticsRecovered => _statics.Count;

    public static GlobalInitialisers Build(HlModule module) =>
        Build(module, new Core.Analysis.ModuleNames(module).FunctionNames);

    /// <summary>Overload taking the callee names directly.</summary>
    /// <remarks>
    /// The callee is identified by name, because an instruction carries only a
    /// findex. Exposing the map keeps that seam testable without a module on disk.
    /// </remarks>
    public static GlobalInitialisers Build(
        HlModule module, IReadOnlyDictionary<int, string> names)
    {
        (Dictionary<int, GlobalInitialiser> globals,
         Dictionary<(string, int), GlobalInitialiser> statics,
         Dictionary<(string, int), string> staticNames) = Evaluate(module, names);

        // Constants the bytecode never stores to, recovered from the module's own
        // constant table rather than from an instruction. Filled last so it never
        // displaces a value actually written by the init function.
        foreach ((int slot, string value) in ConstantTableStrings(module))
            globals.TryAdd(slot, new GlobalInitialiser(GlobalInitialiserKind.Str, "\"" + value.Replace("\"", "\\\"") + "\""));

        return new GlobalInitialisers(globals, statics, staticNames);
    }

    /// <summary>
    /// The string constants a module carries but never stores.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 24,170 of this game's 31,090 global slots are read and <em>never written by
    /// any instruction in the module</em> - not in <c>fun$init</c>, not anywhere.
    /// Their values are not lost. The module's constant table has exactly 24,170
    /// entries, one for each, and a slot's entry names the string it holds:
    /// </para>
    /// <list type="bullet">
    /// <item><c>FieldTypes</c> has length 2 for every one of them, and the first
    /// index lands in the string pool for all 24,170 - never once out of range.</item>
    /// <item>The strings are the game's own: <c>"window-title"</c>,
    /// <c>"GPU Memory full"</c>, <c>"Play_Music"</c>, <c>"Can't dispose previous
    /// scene"</c>. Read as type indices instead, the same numbers name unrelated
    /// classes.</item>
    /// <item>Spot-checked against their use sites and exact every time:
    /// <c>Const.get</c> throws <c>global[1282]</c> concatenated with an id, and it is
    /// <c>"Invalid constant value: "</c>; <c>Const.colorCode</c> returns
    /// <c>global[1283]</c> + hex and it is <c>"#"</c>; <c>Const.reload</c> passes
    /// <c>global[1285]</c> as the table name and it is <c>"constant"</c>.</item>
    /// </list>
    /// <para>
    /// This was the blocker on <c>Const</c> for most of the project's life. Every
    /// string it holds - <c>WORLD_LEVEL_NAME</c>, <c>FILE_LOG</c>,
    /// <c>VERSION_BUILD_TIME</c> - was declared uninitialised with a note saying no
    /// value exists in the bytecode. The value exists; it just is not an operand of
    /// any instruction.
    /// </para>
    /// <para>
    /// Only slots the table names <em>and</em> whose declared type is String are
    /// read. The same table also carries collector bookkeeping for other slots, where
    /// the first index means a type rather than a string, and reading that as text
    /// would put class names in string constants.
    /// </para>
    /// </remarks>
    private static IEnumerable<(int Slot, string Value)> ConstantTableStrings(HlModule module)
    {
        foreach (HlConstant c in module.Constants)
        {
            if (c.FieldTypes.Length == 0) continue;
            if ((uint)c.GlobalIndex >= (uint)module.Globals.Length) continue;
            if ((uint)module.Globals[c.GlobalIndex] >= (uint)module.Types.Length) continue;

            // `String` is an object type in the table, not the `string` primitive.
            if (module.Types[module.Globals[c.GlobalIndex]] is not ObjectType { Name: "String" })
                continue;

            int textIndex = c.FieldTypes[0];
            if ((uint)textIndex >= (uint)module.Strings.Length) continue;

            yield return (c.GlobalIndex, module.Strings[textIndex]);
        }
    }

    /// <summary>A register's known value. Default means unknown.</summary>
    /// <remarks>
    /// <c>Text</c> is never null - <c>default</c> would leave it so, and every read of
    /// it would need a guard that one would eventually forget. An empty string is
    /// what "unknown" looks like here.
    /// </remarks>
    /// <summary>
    /// A register's known value. A class rather than a struct so that "unknown" can
    /// be null: a <c>default(struct)</c> leaves its <c>Text</c> null no matter what the
    /// property initialiser says, and every read then needs a guard.
    /// </summary>
    private sealed record Known(GlobalInitialiserKind Value, string Text, int Number = 0)
    {
        public Known(GlobalInitialiserKind value, int number) : this(value, "", number) { }

        /// <summary>The type of a register, before any value is known for it.</summary>
        public static Known OfType(string typeName) => new(GlobalInitialiserKind.Class, typeName);
    }

    /// <summary>
    /// Whether a known value is one the emitter can honestly write out.
    /// </summary>
    /// <remarks>
    /// The test is <em>not</em> "is <c>Text</c> non-empty". An <c>Int</c> keeps its
    /// value in <c>Number</c> and renders to it only in <see cref="Render"/>, so
    /// testing the text rejects every integer in the module while letting the floats
    /// beside them through - which is exactly how <c>$Const</c> came back holding six
    /// of its sixty-four constants, all of them <c>Float</c>.
    /// <para>
    /// A class handle still has to carry a name. It is built from a <c>Type</c> op
    /// whose operand is a *type index*, and when that op cannot be followed the path
    /// stays empty; rendering that would emit a declaration with no value, so it is
    /// rejected rather than written as a bare class name that does not compile.
    /// </para>
    /// </remarks>
    private static bool IsRecordable(Known v) =>
        v.Text.Length > 0 || v.Value == GlobalInitialiserKind.Int;

    private static (Dictionary<int, GlobalInitialiser> Globals,
        Dictionary<(string, int), GlobalInitialiser> Statics,
        Dictionary<(string, int), string> StaticNames) Evaluate(
        HlModule module, IReadOnlyDictionary<int, string> names)
    {
        var found = new Dictionary<int, GlobalInitialiser>();
        var statics = new Dictionary<(string, int), GlobalInitialiser>();
        var staticNames = new Dictionary<(string, int), string>();

        // The init function is addressed by findex, not by position in the list;
        // indexing with the raw value picks a different function entirely.
        HlFunction? init = null;
        foreach (HlFunction f in module.Functions)
            if (f.FunctionIndex == module.EntryPoint) { init = f; break; }

        if (init is null) return (found, statics, staticNames);

        var values = new Dictionary<int, Known?>();
        var arrays = new Dictionary<int, Dictionary<int, Known?>>();

        var code = init.Instructions;

        for (int at = 0; at < code.Length; at++)
        {
            HlInstruction ins = code[at];
            if (ins.Operands.IsEmpty) continue;

            int dst = ins.Operands[0];
            ImmutableArray<int> a = ins.Operands;
            string Callee() => a.Length > 1 && names.TryGetValue(a[1], out string? n) ? n : "";

            switch (ins.Opcode)
            {
                case HlOpcode.Type:
                    values[dst] = (uint)a[1] < (uint)module.Types.Length
                        ? new Known(GlobalInitialiserKind.Class, module.Types[a[1]].ToString())
                        : default;
                    break;

                case HlOpcode.String:
                    values[dst] = new Known(GlobalInitialiserKind.Str,
                        (uint)a[1] < (uint)module.Strings.Length ? module.Strings[a[1]] : "");
                    break;

                // The operand is an *index into the module's integer pool*, not the number
                // itself - the same shape `hlx-boot` reads through `code->ints[]`.
                // Treating it as the value made every recovered Int wrong by
                // whatever its pool position happened to be, and it is why the
                // `$Const` constants came back empty rather than merely wrong.
                case HlOpcode.Int:
                    values[dst] = (uint)a[1] < (uint)module.Ints.Length
                        ? new Known(GlobalInitialiserKind.Int, (int)module.Ints[a[1]])
                        : null;
                    break;

                case HlOpcode.Float:
                    values[dst] = (uint)a[1] < (uint)module.Floats.Length
                        ? new Known(GlobalInitialiserKind.Float,
                            module.Floats[a[1]].ToString("R", System.Globalization.CultureInfo.InvariantCulture))
                        : null;
                    break;

                case HlOpcode.Bool:
                    // A Bool op carries its value as an operand.
                    values[dst] = new Known(GlobalInitialiserKind.Bool, a[1] != 0 ? "true" : "false");
                    break;
                case HlOpcode.Null:  values[dst] = new Known(GlobalInitialiserKind.Null, "null"); break;

                // A static's value can arrive by reading a global rather than through a
                // register: `GetGlobal r13, global[1733] ; SetField $Const, field[5], r13`.
                //
                // A store can also *precede* the global it reads - the init function is
                // not a straight line - so this looks back through what has been
                // recovered rather than only at what has been seen so far.
                case HlOpcode.GetGlobal:
                    values[dst] = found.GetValueOrDefault(a[1]) is { } g ? new Known(g.Value, g.Text) : null;
                    break;

                // Casts move a value; they do not invent one.
                case HlOpcode.SafeCast or HlOpcode.UnsafeCast or HlOpcode.Mov:
                    values[dst] = a.Length > 1 ? values.GetValueOrDefault(a[1]) : null;
                    break;

                // `Type::initClass(companion, parent, "pkg.Name")` - the string is
                // the only operand that names the value.
                case HlOpcode.Call3 when Callee().EndsWith("initClass", StringComparison.Ordinal):
                {
                    string path = "";
                    foreach (int op in a.Skip(2))
                        if (values.TryGetValue(op, out Known? sk) && sk.Value == GlobalInitialiserKind.Str)
                            path = sk.Text;

                    values[dst] = new Known(GlobalInitialiserKind.Class, path);
                    break;
                }

                case HlOpcode.Call2 or HlOpcode.CallN
                    when Callee().EndsWith("alloc_array", StringComparison.Ordinal):
                {
                    // `std.alloc_array(type, n)` fills with null, and that length is
                    // what makes a later SetArray land where it should.
                    int n = 0;
                    foreach (int op in a.Skip(1))
                        if (values.GetValueOrDefault(op) is { } ik && ik.Value == GlobalInitialiserKind.Int)
                        { n = ik.Number; break; }

                    arrays[dst] = Enumerable.Range(0, Math.Max(0, n)).ToDictionary(i => i, _ => (Known?)null);
                    values[dst] = null;
                    break;
                }

                case HlOpcode.SetArray:
                    if (a.Length >= 3
                        && arrays.TryGetValue(a[0], out Dictionary<int, Known?>? target)
                        && values.GetValueOrDefault(a[1]) is { } sIdx
                        && sIdx.Value == GlobalInitialiserKind.Int)
                        target[sIdx.Number] = values.GetValueOrDefault(a[2]);
                    values[dst] = null;
                    break;

                case HlOpcode.GetArray:
                {
                    Known? got = null;
                    if (a.Length >= 3
                        && arrays.TryGetValue(a[1], out Dictionary<int, Known?>? source)
                        && values.GetValueOrDefault(a[2]) is { } gIdx
                        && gIdx.Value == GlobalInitialiserKind.Int
                        && source.GetValueOrDefault(gIdx.Number) is { } slot)
                        got = slot;

                    values[dst] = got;
                    break;
                }

                case HlOpcode.SetGlobal:
                {
                    if (a.Length < 2) break;

                    // The next instruction usually names what was just stored.
                    GlobalInitialiser? named = NameOfNextStore(module, init, at);
                    if (named is not null) { found[a[0]] = named; break; }

                    // Only a value we actually modelled. `default` is an unknown
                    // register, and storing it turns thousands of unknowns into
                    // thousands of values that all render as the empty string.
                    // The test is the *text*, not the kind: a class reference carries
                    // its kind from `Type` long before it learns its name, and
                    // rejecting on kind threw away every one of them.
                    // `TryGetValue` reports success for a *stored null*, so the value itself
                    // still has to be checked. Two maps are in play here: what a
                    // register holds, and what the init function wrote - and a null
                    // in either is "unknown", never a value.
                    if (values.GetValueOrDefault(a[1]) is { } v && IsRecordable(v))
                    {
                        found[a[0]] = Render(v);
                    }
                    break;
                }

                // Writes *through* a register, and for a companion object it is the
                // one place a static field's initial value is visible: every
                // `Const.STENCIL_NONE` is stored by a `SetField $Const, field[N]`.
                // Reading it as an assignment would be wrong for two reasons - it
                // configures the class an earlier initClass built, and the target is
                // a field, not the register.
                case HlOpcode.SetField:
                    RecordStatic(module, init, at, values, statics, staticNames);
                    break;

                case HlOpcode.SetThis or HlOpcode.Incr or HlOpcode.Decr
                     or HlOpcode.Shl or HlOpcode.SShr or HlOpcode.UShr:
                    break;

                default:
                    values[dst] = null;
                    break;
            }
        }

        return (found, statics, staticNames);
    }

    /// <summary>
    /// Records a static field's initial value from a <c>SetField</c> on a companion.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A class's constants never pass through a global slot - they are written
    /// straight onto the companion, one <c>SetField</c> each:
    /// <code>
    /// Int r5, 0 ; GetGlobal r1254, global[1013] ; SetField r1254, field[6], r5
    /// </code>
    /// </para>
    /// <para>
    /// The slot in that instruction is <b>not</b> an index into the companion's own
    /// field table. A companion is an object like any other, so its slots begin after
    /// the ones it inherits; <c>$Const</c> starts storing at <c>field[5]</c> while
    /// <c>Const.WORLD_LEVEL_NAME</c> is the companion's own <c>field[0]</c>. Indexing
    /// directly therefore names the wrong constant - a String landing on
    /// <c>BlockSize</c>, a Float - which is a plausible, compilable, wrong value.
    /// </para>
    /// <para>
    /// The companion is read from the <em>global's</em> type, not the register's.
    /// <c>hlx-boot</c>'s <c>staticfields.c</c> resolves it that way - and
    /// <c>farever-mods/game-version-driver</c> asks it for exactly
    /// <c>$Const.VERSION_MAJOR</c> and friends - so the two implementations agree on
    /// which constant a slot names. Reading the register instead picks whatever the
    /// compiler inferred for it, which is not reliably the companion.
    /// </para>
    /// <para>
    /// <b>What this cannot reach.</b> Of <c>$Const</c>'s fifty-six stores this
    /// pattern accepts, twenty-one are recovered. The rest are two kinds, neither of
    /// which is a constant:
    /// </para>
    /// <list type="bullet">
    /// <item>Thirty-one arrive as <c>SetField</c> - <c>Camera</c>, <c>Hero</c>,
    /// <c>Classes</c> and the rest are the game's singletons, built at runtime by
    /// <c>initClass</c>. Naming one would invent a value.</item>
    /// <item>Three arrive as <c>GetGlobal</c> from a slot <b>no function in the module
    /// writes</b> - <c>WORLD_LEVEL_NAME</c>, <c>VERSION_BUILD_TIME</c>,
    /// <c>FILE_LOG</c>. Searched over every instruction of every function, not just
    /// the init one. There is no store to follow, so no value exists in the bytecode
    /// to recover.</item>
    /// </list>
    /// <para>
    /// Both stay honest placeholders. That is the rule: a recovered value that is
    /// wrong is worse than none, because it compiles and lies.
    /// </para>
    /// </remarks>
    private static void RecordStatic(
        HlModule module, HlFunction init, int at,
        Dictionary<int, Known?> values, Dictionary<(string, int), GlobalInitialiser> found,
        Dictionary<(string, int), string> staticNames)
    {
        HlInstruction ins = init.Instructions[at];
        if (ins.Operands.Length < 3) return;
        if ((uint)ins.Operands[0] >= (uint)init.Registers.Length) return;

        // The companion is identified by the `GetGlobal` that loads it, and its type
        // read from the *global table* rather than the register's declared type.
        // `hlx-boot`'s `staticfields.c` resolves it the same way, and that is what
        // makes the pattern match: the register's type is whatever the compiler
        // inferred, which is not reliably the companion.
        if (at < 2) return;

        HlInstruction load = init.Instructions[at - 1];
        if (load.Opcode != HlOpcode.GetGlobal || load.Operands.Length < 2) return;
        if (load.Operands[0] != ins.Operands[0]) return;

        int globalIndex = load.Operands[1];
        if ((uint)globalIndex >= (uint)module.Globals.Length) return;
        if ((uint)module.Globals[globalIndex] >= (uint)module.Types.Length) return;
        if (module.Types[module.Globals[globalIndex]] is not ObjectType companion) return;

        if (!companion.Name.Contains('$')) return;

        // A register with no value is unknown; anything else is a constant worth
        // recording. The test used to be `Text.Length > 0`, which is not the same
        // question - an Int carries its value in `Number` and leaves `Text` empty,
        // so every integer constant was dropped while the floats beside it came
        // through. That is what left `$Const` at six of sixty-four: its stencil
        // and version fields are all `Int`, and its sizes are all `Float`.
        if (values.GetValueOrDefault(ins.Operands[2]) is not { } v || !IsRecordable(v)) return;

        string? name = StaticFieldName(module, companion, ins.Operands[1]);
        if (string.IsNullOrEmpty(name)) return;
        if (name.StartsWith("__", StringComparison.Ordinal)) return;

        found[(companion.Name, ins.Operands[1])] = Render(v);
        staticNames[(companion.Name, ins.Operands[1])] = name;
    }

    /// <summary>The field a companion's static slot actually names.</summary>
    /// <remarks>
    /// The offset is derived from the class the companion belongs to: the statics sit
    /// above the instance fields it inherits, and that count is what the instruction's
    /// slot counts through.
    /// </remarks>
    private static string? StaticFieldName(HlModule module, ObjectType companion, int slot)
    {
        int inherited = Core.Analysis.ModuleNames.AncestorFieldCount(module, companion);
        return CompanionFieldName(module, companion, slot - inherited);
    }

    /// <summary>
    /// The static field's own name for the slot a <c>SetField</c> addressed.
    /// </summary>
    /// <remarks>
    /// The slot in the instruction is not an index into the companion's field table -
    /// it counts through the fields the companion inherits. Emitting against the raw
    /// slot put a String constant onto <c>BlockSize</c>: plausible, compilable, wrong.
    /// </remarks>
    public string StaticName(string companion, int field) =>
        _staticNames.TryGetValue((companion, field), out string? n) ? n : "";

    private readonly IReadOnlyDictionary<(string Companion, int Field), string> _staticNames;


    /// <summary>
    /// Resolves a store through the <c>SetField</c> that follows it: that field's
    /// companion slot names the constant the global just received.
    /// </summary>
    private static GlobalInitialiser? NameOfNextStore(
        HlModule module, HlFunction init, int at)
    {
        if (at + 1 >= init.Instructions.Length) return null;

        HlInstruction next = init.Instructions[at + 1];
        if (next.Opcode != HlOpcode.SetField || next.Operands.Length < 3) return null;

        // Operands are *registers*, not type indices. Reading `module.Types[...]` with
        // one silently yields an unrelated type - a FunctionType here - so every
        // lookup failed and the port recovered 258 of the 535 the offline prototype
        // found. The register's declared type is the companion.
        if ((uint)next.Operands[0] >= (uint)init.Registers.Length) return null;
        if (init.Registers[next.Operands[0]] is not ObjectType companion) return null;

        string? name = CompanionFieldName(module, companion, next.Operands[1]);
        if (string.IsNullOrEmpty(name)) return null;

        // HashLink keeps its own bookkeeping on the same table: `__meta__` is the
        // enum's metadata map, `__evalues__` the constructor array, `__type__` and
        // `__implementedBy__` the reflection handles. None of these was written by
        // the Haxe source, so naming one as a constant invents a value - 788 of the
        // 1,661 were exactly this.
        if (name.StartsWith("__", StringComparison.Ordinal)) return null;

        // `$Feature` is the companion of `Feature`; the `$` may sit mid-name.
        return new GlobalInitialiser(
            GlobalInitialiserKind.EnumConst, TrimDollars(companion.Name) + "." + name);
    }

    /// <summary>
    /// A companion slot's name.
    /// </summary>
    /// <remarks>
    /// The companion's own table is consulted first, then each parent in turn. That
    /// order is the opposite of the base-first walk used for instance fields, and it
    /// has to be: a companion's slots index <em>its</em> static table, so looking at a
    /// parent first resolves the wrong entry - which is how a first port recovered 258
    /// of the 535 the offline prototype found, every miss being a slot that existed
    /// on the companion itself.
    /// </remarks>
    private static string? CompanionFieldName(HlModule module, ObjectType companion, int slot)
    {
        var seen = new List<ObjectType>();
        for (ObjectType? level = companion; level is not null; level = SuperOf(module, level) as ObjectType)
        {
            if ((uint)slot < (uint)level.Fields.Length) return level.Fields[slot].Name;

            seen.Add(level);

            // A parent's own table is entered at its *base* offset, so the slot to ask
            // there is the one left after this level's fields.
            int remaining = slot - level.Fields.Length;
            if (remaining < 0) break;
            slot = remaining;
        }

        return null;
    }

    /// <summary>A companion name without its `$` markers: `h3d.mat.$Filter` is the companion of `h3d.mat.Filter`.</summary>
    private static string TrimDollars(string name) => name.Replace("$", "");

    private static HlType? SuperOf(HlModule module, ObjectType type) =>
        type.SuperIndex is int s && (uint)s < (uint)module.Types.Length ? module.Types[s] : null;

    private static GlobalInitialiser Render(Known k) => k.Value switch
    {
        GlobalInitialiserKind.Str => new(GlobalInitialiserKind.Str, "\"" + k.Text.Replace("\"", "\\\"") + "\""),
        GlobalInitialiserKind.Int => new(GlobalInitialiserKind.Int, k.Number.ToString()),
        _ => new(k.Value, k.Text),
    };
}