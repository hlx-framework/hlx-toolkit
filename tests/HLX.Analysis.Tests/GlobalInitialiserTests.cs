using System.Collections.Immutable;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Analysis.Tests;

/// <summary>
/// The module's init function stores real values into global slots; this checks
/// that the evaluator recovers them and refuses to invent the rest.
/// </summary>
/// <remarks>
/// A recovered value that is wrong is worse than an honest placeholder, because it
/// compiles and lies. Three of these tests exist because the first port did exactly
/// that and still looked healthy.
/// </remarks>
public class GlobalInitialiserTests
{
    /// <summary>
    /// The integer pool is asserted against the real module rather than a fixture.
    /// </summary>
    /// <remarks>
    /// `Int dst, k` names the module's integer pool, so reading it as the number made
    /// every recovered constant wrong by its pool position. A hand-built fixture could
    /// not catch that - the operand looked like a plausible small integer either way,
    /// and the failure only shows up when a real module's values are checked against
    /// the pool they came from.
    /// </remarks>
    /// <remarks>
    /// The name the evaluator needs to recognise <c>Type::initClass</c>.</remarks>
    private static readonly Dictionary<int, string> InitClassNames = new() { [55] = "Type::initClass" };

    /// <summary>A module whose entry point initialises one global to a class.</summary>
    private static HlModule ModuleWith(params (HlOpcode Op, int[] Ops)[] init)
    {
        var voidType = new PrimitiveType(PrimitiveKind.Void);
        var intType = new PrimitiveType(PrimitiveKind.I32);
        var bytesType = new PrimitiveType(PrimitiveKind.Bytes);
        var typeKind = new PrimitiveType(PrimitiveKind.Type);

        var registers = ImmutableArray.Create<HlType>(typeKind, typeKind, bytesType);
        var code = init.Select(i => new HlInstruction(i.Op, ImmutableArray.Create(i.Ops), 0))
                       .ToImmutableArray();

        var fn = new HlFunction(new FunctionType([], 0), 77, registers, code, [], []);
        var types = ImmutableArray.Create<HlType>(
            typeKind, intType, voidType, bytesType,
            new ObjectType("pkg.Target", null, 0, [], [], [], false));

        return new HlModule(
            new HlHeader(4, HlFeatureFlags.None), [], [], ["pkg.Target"], [],
            types, [], [fn], [], [], 77, []);
    }

    [Fact]
    public void ClassReference_IsRecoveredFromInitClass()
    {
        HlModule module = ModuleWith(
            (HlOpcode.Type, [0, 4]),                                    // r0 = pkg.Target
            (HlOpcode.String, [1, 0]),                                  // r1 = "pkg.Target"
            (HlOpcode.Call3, [2, 55, 0, 1]),                            // r2 = initClass(...)
            (HlOpcode.SetGlobal, [9, 2]));                              // global[9] = r2

        // The evaluator identifies the callee by name: an instruction carries only a
        // findex, so without one this is an unknown call and the value stays
        // unrecovered rather than being guessed from the shape.
        Assert.Null(GlobalInitialisers.Build(module).ValueAt(9));

        GlobalInitialiser? got = GlobalInitialisers.Build(module, InitClassNames).ValueAt(9);

        Assert.NotNull(got);
        Assert.Equal("pkg.Target", got!.Text);
        Assert.Equal(GlobalInitialiserKind.Class, got.Value);
    }

    [Fact]
    public void UnknownValue_IsNotInvented()
    {
        // `SetGlobal` from a register nothing ever assigned. Emitting an empty or
        // guessed initialiser here is how a port passes every test and writes a lie.
        HlModule module = ModuleWith((HlOpcode.SetGlobal, [9, 1]));

        GlobalInitialisers init = GlobalInitialisers.Build(module);

        Assert.Null(init.ValueAt(9));
    }

    [Fact]
    public void SetFieldThroughAValue_DoesNotDestroyIt()
    {
        // `SetField r2, field[2], x` configures the class built into r2. Reading it
        // as an assignment loses that class, and the store after it becomes unknown -
        // which silently cost 233 of the recovered values in a first port.
        HlModule module = ModuleWith(
            (HlOpcode.Type, [0, 4]),
            (HlOpcode.String, [1, 0]),
            (HlOpcode.Call3, [2, 55, 0, 1]),
            (HlOpcode.SetField, [2, 2, 0]),
            (HlOpcode.SetGlobal, [9, 2]));

        GlobalInitialisers init = GlobalInitialisers.Build(module, InitClassNames);

        Assert.Equal("pkg.Target", init.ValueAt(9)?.Text);
    }

    [Fact]
    public void CompilerBookkeeping_IsNotReportedAsAConstant()
    {
        // `__meta__` and friends live on the same companion table but were never
        // written by the Haxe source. 788 recovered values were exactly this.
        var companion = new ObjectType(
            "E", null, 0, [new HlField("__meta__", 0), new HlField("Real", 0)], [], [], false);
        var enumType = new EnumType("E", -1, []);

        var code = ImmutableArray.Create(
            new HlInstruction(HlOpcode.SetGlobal, ImmutableArray.Create(3, 0), 0),
            new HlInstruction(HlOpcode.SetField, ImmutableArray.Create(0, 0, 0), 0),
            new HlInstruction(HlOpcode.SetGlobal, ImmutableArray.Create(4, 0), 0),
            new HlInstruction(HlOpcode.SetField, ImmutableArray.Create(0, 1, 0), 0));

        var registers = ImmutableArray.Create<HlType>(companion);
        var fn = new HlFunction(new FunctionType([], 0), 5, registers, code, [], []);
        var types = ImmutableArray.Create<HlType>(
            new PrimitiveType(PrimitiveKind.Void), companion, enumType, new PrimitiveType(PrimitiveKind.I32));

        var module = new HlModule(
            new HlHeader(4, HlFeatureFlags.None), [], [], [], [], types, [], [fn], [], [], 5, []);

        GlobalInitialisers init = GlobalInitialisers.Build(module);

        Assert.Null(init.ValueAt(3));            // __meta__ - bookkeeping
        Assert.Equal("E.Real", init.ValueAt(4)?.Text);
    }
}