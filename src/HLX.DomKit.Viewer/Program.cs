using System.Collections.Immutable;
using HLX.Core;
using HLX.Core.Analysis;
using HLX.Core.IO;

namespace HLX.DomKit.Viewer;

public static class Program
{
    private const string RegistryType = "domkit.Component";
    private const string RegistryField = "COMPONENTS";
    private const string MapType = "haxe.ds.StringMap";
    private const string MapSet = "set";

    private sealed record ComponentClass(string ClassName, string? Id, string? Constructed, bool IdInPool);

    private sealed class DomKitShapeException(string message) : Exception(message);

    public static int Main(string[] args)
    {
        if (args.Length < 1)
            return Fail("Usage: hlx-domkit-viewer <file.hl|hlboot.dat> [registrars|components]");

        string path = args[0];
        if (!File.Exists(path)) return Fail($"File not found: {path}");

        HlModule module;
        try
        {
            Console.WriteLine($"Parsing {path}...");
            using var stream = File.OpenRead(path);
            module = HlReader.Read(stream);
        }
        catch (Exception e)
        {
            return Fail($"Failed to read {path}: {e.Message}");
        }
        Console.WriteLine($"Parsed OK - {module.Types.Length} types, {module.Functions.Length} functions, {module.Natives.Length} natives.");

        var names = new ModuleNames(module);
        string cmd = args.Length > 1 ? args[1] : "components";

        try
        {
            return cmd switch
            {
                "registrars" => Registrars(module, names),
                "components" => Components(module, names),
                _ => Fail($"Unknown command: {cmd} (expected 'registrars' or 'components')"),
            };
        }
        catch (DomKitShapeException e)
        {
            return Fail($"{e.Message}\nThis module does not have the shape domkit's component registration expects.");
        }
    }

    private static int Registrars(HlModule module, ModuleNames names)
    {
        var registrars = FindRegistrars(module, names);
        Console.WriteLine();
        Console.WriteLine($"# registrar(s): {registrars.Count} function(s) register into {RegistryType}.{RegistryField}");
        Console.WriteLine("# component class\tid\tid-in-string-pool\tconstructed class");

        var classes = CallersOf(module, names, registrars)
            .OrderBy(c => c.ClassName, StringComparer.Ordinal)
            .ToList();

        int noId = classes.Count(c => c.Id is null);
        int noConstructed = classes.Count(c => c.Constructed is null);
        foreach (var c in classes)
            Console.WriteLine($"{c.ClassName}\t{c.Id ?? "<not a component>"}\t{(c.IdInPool ? "yes" : "-")}\t{c.Constructed ?? "<unresolved>"}");

        Console.WriteLine();
        Console.WriteLine($"# {classes.Count} component class(es), {noId} without a derivable id, {noConstructed} without a readable constructed class");
        return noId == 0 && noConstructed == 0 ? 0 : 1;
    }

    private static int Components(HlModule module, ModuleNames names)
    {
        var registrars = FindRegistrars(module, names);
        var classes = CallersOf(module, names, registrars).Where(c => c.Id is not null).ToList();

        var dupes = classes.GroupBy(c => c.Id!, StringComparer.Ordinal)
                           .Where(g => g.Count() > 1)
                           .Select(g => $"{g.Key} <- {string.Join(", ", g.Select(c => c.ClassName))}")
                           .ToList();
        if (dupes.Count > 0)
            throw new DomKitShapeException("Derived id collision - the game's registry holds one entry per id:\n    "
                                          + string.Join("\n    ", dupes));

        var notInPool = classes.Where(c => !c.IdInPool).Select(c => $"{c.Id} ({c.ClassName})").ToList();
        if (notInPool.Count > 0)
            throw new DomKitShapeException(
                "These ids are not literals in the module's string pool, so the game cannot accept them. " +
                "The id naming rule has changed:\n    " + string.Join("\n    ", notInPool));

        foreach (var c in classes.OrderBy(c => c.Id, StringComparer.Ordinal))
            Console.WriteLine($"{c.Id}\t{c.ClassName}\t{c.Constructed ?? ""}");

        Console.WriteLine();
        Console.WriteLine($"# {classes.Count} component(s), every id verified against the module's string pool");
        return 0;
    }

    private static HashSet<int> FindRegistrars(HlModule module, ModuleNames names)
    {
        int? mapSet = names.FindStaticMethod(MapType, MapSet)
            ?? throw new DomKitShapeException($"{MapType}.{MapSet} is not a static method in this module");

        if (names.FindType(RegistryType) is not int instanceIdx || module.Types[instanceIdx] is not ObjectType instance)
            throw new DomKitShapeException($"{RegistryType} is not a class in this module");

        string companionName = ModuleNames.CompanionNameOf(instance.Name);
        if (names.FindType(companionName) is not int companionIdx || module.Types[companionIdx] is not ObjectType companion)
            throw new DomKitShapeException($"companion {companionName} is not a class in this module");

        int fieldIdx = AbsoluteFieldIndex(module, companion, RegistryField);
        Console.WriteLine($"# registry type {companionName} = type#{companionIdx}, {RegistryField} at absolute field[{fieldIdx}]");
        if (fieldIdx < 0)
            throw new DomKitShapeException($"{RegistryType}.{RegistryField} is not a field of {companionName}");

        var companionGlobals = new HashSet<int>();
        for (int g = 0; g < module.Globals.Length; g++)
            if (module.Globals[g] == companionIdx) companionGlobals.Add(g);

        Console.WriteLine($"# globals holding {companionName}: {(companionGlobals.Count == 0 ? "none" : string.Join(",", companionGlobals.OrderBy(x => x).Take(8)))}");
        if (companionGlobals.Count == 0)
            throw new DomKitShapeException($"no module global holds {companionName}, so the registry cannot be reached");

        const byte Unset = 0, Companion = 1, Registry = 2;
        var registrars = new HashSet<int>();

        foreach (var fn in module.Functions)
        {
            var state = new byte[fn.Registers.Length];
            foreach (var ins in fn.Instructions)
            {
                var ops = ins.Operands;
                var kinds = HlOpcodeInfo.Operands(ins.Opcode);
                bool dstIsReg = kinds.Length >= 1 && kinds[0] == HlOperandKind.Register && ops.Length >= 1
                                && (uint)ops[0] < (uint)state.Length;

                if (ins.Opcode == HlOpcode.GetGlobal && ops.Length >= 2 && companionGlobals.Contains(ops[1]) && dstIsReg)
                {
                    state[ops[0]] = Companion;
                    continue;
                }

                if (ins.Opcode == HlOpcode.Field && ops.Length >= 3 && ops[2] == fieldIdx
                    && (uint)ops[1] < (uint)state.Length && state[ops[1]] == Companion && dstIsReg)
                {
                    state[ops[0]] = Registry;
                    continue;
                }

                int argSlot = FirstArgumentIndex(ins.Opcode, ops.Length);
                if (argSlot >= 0 && (uint)ops[argSlot] < (uint)state.Length && state[ops[argSlot]] == Registry
                    && CallsFindex(ins.Opcode, ops, mapSet.Value))
                {
                    registrars.Add(fn.FunctionIndex);
                    break;
                }

                // NullCheck has a register at operand 0 and writes nothing, so it must not clobber.
                if (dstIsReg && WritesDestination(ins.Opcode)) state[ops[0]] = Unset;
            }
        }

        if (registrars.Count == 0)
            throw new DomKitShapeException($"no function calls {MapType}.{MapSet} on {RegistryType}.{RegistryField}");

        Console.WriteLine();
        foreach (int f in registrars.OrderBy(x => x))
            Console.WriteLine($"# registrar: fn#{f}  {names.Function(f)}");

        return registrars;
    }

    private static bool CallsFindex(HlOpcode op, ImmutableArray<int> ops, int findex) =>
        op is HlOpcode.Call0 or HlOpcode.Call1 or HlOpcode.Call2 or HlOpcode.Call3
            or HlOpcode.Call4 or HlOpcode.CallN
        && ops.Length >= 2 && ops[1] == findex;

    private static bool WritesDestination(HlOpcode op) => op is not (
        HlOpcode.Label or HlOpcode.Assert or HlOpcode.Nop
        or HlOpcode.Ret or HlOpcode.Throw or HlOpcode.Rethrow or HlOpcode.Switch
        or HlOpcode.SetGlobal or HlOpcode.SetThis or HlOpcode.SetEnumField
        or HlOpcode.NullCheck or HlOpcode.EndTrap or HlOpcode.Trap or HlOpcode.Catch
        or HlOpcode.JTrue or HlOpcode.JFalse or HlOpcode.JNull or HlOpcode.JNotNull
        or HlOpcode.JSLt or HlOpcode.JSGte or HlOpcode.JSGt or HlOpcode.JSLte
        or HlOpcode.JULt or HlOpcode.JUGte or HlOpcode.JNotLt or HlOpcode.JNotGte
        or HlOpcode.JEq or HlOpcode.JNotEq or HlOpcode.JAlways);

    // CallN is (dst, findex, nArgs, args...), so its first argument sits at slot 3, not 2.
    private static int FirstArgumentIndex(HlOpcode op, int operandCount) => op switch
    {
        HlOpcode.Call1 or HlOpcode.Call2 or HlOpcode.Call3 or HlOpcode.Call4
            => operandCount >= 3 ? 2 : -1,
        HlOpcode.CallN => operandCount >= 4 ? 3 : -1,
        _ => -1,
    };

    private static List<ComponentClass> CallersOf(HlModule module, ModuleNames names, HashSet<int> registrars)
    {
        var pool = new HashSet<string>(module.Strings, StringComparer.Ordinal);
        var list = new List<ComponentClass>();
        foreach (var fn in module.Functions)
        {
            if (!CallsAnyOf(fn, registrars)) continue;
            string className = names.Owner(fn.FunctionIndex);
            string? id = IdFor(className);
            list.Add(new ComponentClass(className, id, ConstructedClass(fn, module, names), id is not null && pool.Contains(id)));
        }
        return list;
    }

    private static bool CallsAnyOf(HlFunction fn, HashSet<int> targets)
    {
        foreach (var ins in fn.Instructions)
        {
            var kinds = HlOpcodeInfo.Operands(ins.Opcode);
            int n = Math.Min(ins.Operands.Length, kinds.Length);
            for (int oi = 0; oi < n; oi++)
                if (kinds[oi] == HlOperandKind.FunctionRef && targets.Contains(ins.Operands[oi]))
                    return true;
        }
        return false;
    }

    private static string? IdFor(string className)
    {
        string shortName = ModuleNames.ShortName(className);
        if (shortName == "Component") return null;

        string baseName;
        if (shortName.Length > 4 && shortName.StartsWith("Comp", StringComparison.Ordinal))
            baseName = shortName[4..];
        else if (shortName.Length > 4 && shortName.EndsWith("Comp", StringComparison.Ordinal))
            baseName = shortName[..^4];
        else
            return null;

        return HaxeToCss(baseName);
    }

    // Port of domkit.CssParser::haxeToCss (fn#13086), the function the game uses to spell tags.
    internal static string HaxeToCss(string name)
    {
        if (name.ToUpperInvariant() == name)
            return name.ToLowerInvariant().Replace('_', '-');

        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is >= 'A' and <= 'Z')
            {
                if (i > 0) sb.Append('-');
                sb.Append((char)(c - 'A' + 'a'));
            }
            else if (c == '_')
            {
                sb.Append('-');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string? ConstructedClass(HlFunction fn, HlModule module, ModuleNames names)
    {
        foreach (var ins in fn.Instructions)
        {
            if (ins.Opcode is not (HlOpcode.StaticClosure or HlOpcode.InstanceClosure)) continue;
            if (ins.Operands.Length < 1) continue;
            int dst = ins.Operands[0];
            if ((uint)dst >= (uint)fn.Registers.Length) continue;
            if (fn.Registers[dst] is not FunctionType ft) continue;
            if ((uint)ft.ReturnType >= (uint)module.Types.Length) continue;
            return names.Type(ft.ReturnType);
        }
        return null;
    }

    private static int AbsoluteFieldIndex(HlModule module, ObjectType type, string fieldName)
    {
        int ancestor = ModuleNames.AncestorFieldCount(module, type);
        for (int i = 0; i < type.Fields.Length; i++)
            if (type.Fields[i].Name == fieldName) return ancestor + i;
        return -1;
    }

    private static int Fail(string msg)
    {
        Console.Error.WriteLine(msg);
        return 1;
    }
}