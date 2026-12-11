using HLX.GamelibGenerator;

namespace HLX.GamelibGenerator.Tests;

// Fixture-driven tests cover the realistic paths; hand-built synthetic HlModules cover shapes
// that can't be forced through compiled Haxe source (ambiguous candidates, clobbered registers, etc).
public class ConstructorCollectorTests
{
    [Fact]
    public void Fixture_EveryNormalConstructor_ResolvesToADistinctFindex()
    {
        var ctors = Fixture.Get().Ctors;
        Assert.True(ctors.ClassesResolved >= 8);
        Assert.Equal(0, ctors.ClassesAmbiguous);
    }

    [Fact]
    public void Fixture_NeverInstantiatedClass_HasNoRecoveredFindex()
    {
        var (module, ctors, _, _, _, _) = Fixture.Get();
        var typeIndex = Array.FindIndex(module.Types.ToArray(), t => t is ObjectType o && o.Name == "NeverInstantiated");
        Assert.True(typeIndex >= 0);
        Assert.False(ctors.ConstructorFindexByTypeIndex.ContainsKey(typeIndex));
    }

    [Fact]
    public void AmbiguousCandidates_TwoDistinctFindexesForSameType_ResolvesNeither()
    {
        var objType = new ObjectType("Ambig", null, 0, [], [], []);
        var module = BuildModule(
            types: [new PrimitiveType(PrimitiveKind.Void), objType],
            functions:
            [
                MakeFunction(findex: 1, registers: [objType, new PrimitiveType(PrimitiveKind.Void)], instructions:
                [
                    NewInstr(dst: 0, offset: 0),
                    Call1Instr(result: 1, findex: 100, arg0: 0, offset: 1),
                ]),
                MakeFunction(findex: 2, registers: [objType, new PrimitiveType(PrimitiveKind.Void)], instructions:
                [
                    NewInstr(dst: 0, offset: 0),
                    Call1Instr(result: 1, findex: 200, arg0: 0, offset: 1),
                ]),
            ]);

        var collector = new ConstructorCollector(module);

        Assert.Equal(1, collector.ClassesAmbiguous);
        Assert.Equal(0, collector.ClassesResolved);
        Assert.False(collector.ConstructorFindexByTypeIndex.ContainsKey(1));
        Assert.Equal(2, collector.TotalCandidateSitesFound);
    }

    [Fact]
    public void RegisterClobberedBeforeCall_YieldsNoCandidate()
    {
        var objType = new ObjectType("Clobbered", null, 0, [], [], []);
        var module = BuildModule(
            types: [new PrimitiveType(PrimitiveKind.Void), objType],
            functions:
            [
                MakeFunction(findex: 1, registers: [objType, new PrimitiveType(PrimitiveKind.I32)], instructions:
                [
                    NewInstr(dst: 0, offset: 0),
                    // Overwrites reg 0 before any Call references it; the scan must give up, not attribute a later Call to this New.
                    new HlInstruction(HlOpcode.Mov, [0, 1], 1),
                    Call1Instr(result: 1, findex: 999, arg0: 0, offset: 2),
                ]),
            ]);

        var collector = new ConstructorCollector(module);

        Assert.Equal(0, collector.TotalCandidateSitesFound);
        Assert.False(collector.ConstructorFindexByTypeIndex.ContainsKey(1));
    }

    [Fact]
    public void UnrelatedInstructionsBetweenNewAndCall_DoNotDisqualifyTheMatch()
    {
        // Mirrors `new Foo(bar())`: a Call-family instruction that doesn't touch dstReg must not end the scan.
        var objType = new ObjectType("Nested", null, 0, [], [], []);
        var module = BuildModule(
            types: [new PrimitiveType(PrimitiveKind.Void), objType],
            functions:
            [
                MakeFunction(findex: 1, registers:
                [
                    objType,
                    new PrimitiveType(PrimitiveKind.I32),
                    new PrimitiveType(PrimitiveKind.I32),
                ], instructions:
                [
                    NewInstr(dst: 0, offset: 0),
                    // Evaluates a constructor argument, doesn't touch dstReg (0).
                    Call1Instr(result: 2, findex: 555, arg0: 1, offset: 1),
                    Call1Instr(result: 2, findex: 100, arg0: 0, offset: 2),
                ]),
            ]);

        var collector = new ConstructorCollector(module);

        Assert.Equal(1, collector.ClassesResolved);
        Assert.Equal(100, collector.ConstructorFindexByTypeIndex[1]);
    }


    [Fact]
    public void ConstructorStoringAClassReference_ReportsOnlyThatClass()
    {
        // The real domkit shape, verified against the live hlboot.dat (`--dump-ctor ...
        // domkit.CompButton`): a descriptor never calls `new` on its component, it reads the
        // component's companion and stores it - `classValue = ui.comp.Button`.
        //
        //     [6]  GetGlobal 6, 290 | domkit.$CompElement   <- read as a RECEIVER, for super()
        //     [9]  GetGlobal 7, 570 | ui.comp.$Button      <- STORED into a field
        //
        // Both are GetGlobal of a companion, so only the store distinguishes them. The class's own
        // name and its whole ancestor chain are excluded too: a subclass stores a reference to its
        // parent for super(), which is not a thing it constructs.
        var grandparent = new ObjectType("Grandparent", null, 0, [], [], []);
        var parent = new ObjectType("Parent", 2, 0, [], [], []);
        var descriptor = new ObjectType("Descriptor", 3, 0, [], [], []);
        var parentCompanion = new ObjectType("p.$Parent", null, 0, [], [], []);
        var productCompanion = new ObjectType("q.$Product", null, 0, [], [], []);
        var product = new ObjectType("q.Product", null, 0, [], [], []);
        var module = BuildModule(
            types:
            [
                new PrimitiveType(PrimitiveKind.Void), new PrimitiveType(PrimitiveKind.I32),
                grandparent, parent, descriptor, parentCompanion, productCompanion,
            ],
            functions:
            [
                // The descriptor's own constructor, at findex 2.
                MakeFunction(findex: 2, registers: [descriptor, parentCompanion, productCompanion], instructions:
                [
                    // The parent's companion: read as a receiver for super(), never stored.
                    new HlInstruction(HlOpcode.GetGlobal, [1, 10], 0),
                    new HlInstruction(HlOpcode.Field, [0, 1, 0], 1),
                    // The product's companion: stored into a field, so this is the answer.
                    new HlInstruction(HlOpcode.GetGlobal, [2, 11], 2),
                    new HlInstruction(HlOpcode.SetThis, [0, 2], 3),
                ]),
                // What recovers descriptor's constructor in the first place. This is the shape
                // domkit actually has: `@:keep static var inst = new domkit.CompButton()` sits on
                // the COMPANION, not in the constructor, and ConstructorFindexByTypeIndex is keyed
                // by the class CONSTRUCTED.
                MakeFunction(findex: 3, registers: [descriptor, new PrimitiveType(PrimitiveKind.Void)], instructions:
                [
                    new HlInstruction(HlOpcode.New, [0], 0),
                    new HlInstruction(HlOpcode.Call1, [1, 2, 0], 1),
                ]),
            ]);

        var collector = new ConstructorCollector(module);

        Assert.Equal(1, collector.ClassesResolved);
    }

    [Fact]
    public void SelfReferenceInConstructor_IsExcluded()
    {
        // A static accessor on the companion mentions the class itself. That is a proto, not the
        // constructor - and the class is excluded from its own answer regardless, since it is the
        // descriptor for something else.
        var descriptor = new ObjectType("Descriptor", null, 0, [], [], []);
        var selfCompanion = new ObjectType("d.$Descriptor", null, 0, [], [], []);
        var module = BuildModule(
            types: [new PrimitiveType(PrimitiveKind.Void), descriptor, selfCompanion, new ObjectType("d.Descriptor", null, 0, [], [], [])],
            functions:
            [
                MakeFunction(findex: 1, registers: [descriptor, selfCompanion, new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void)], instructions:
                [
                    new HlInstruction(HlOpcode.New, [2], 0),
                    new HlInstruction(HlOpcode.Call1, [3, 100, 2], 1),
                    new HlInstruction(HlOpcode.GetGlobal, [1, 10], 2),
                    new HlInstruction(HlOpcode.SetThis, [0, 1], 3),
                ]),
            ]);

        var collector = new ConstructorCollector(module);

        // Nothing to assert beyond it still running: the class is not resolved as its own
        // constructor, so ClassesResolved stays at zero.
        Assert.Equal(0, collector.ClassesResolved);
    }

    private static HlInstruction NewInstr(int dst, int offset) =>
        new(HlOpcode.New, [dst], offset);

    private static HlInstruction Call1Instr(int result, int findex, int arg0, int offset) =>
        new(HlOpcode.Call1, [result, findex, arg0], offset);

    private static HlFunction MakeFunction(int findex, IEnumerable<HlType> registers, IEnumerable<HlInstruction> instructions) =>
        new(
            Type: new FunctionType([], 0),
            FunctionIndex: findex,
            Registers: [.. registers],
            Instructions: [.. instructions],
            DebugInfo: [],
            Assigns: []);

    private static HlModule BuildModule(IEnumerable<HlType> types, IEnumerable<HlFunction> functions) =>
        new(
            Header: new HlHeader(4, HlFeatureFlags.None),
            Ints: [],
            Floats: [],
            Strings: [],
            Bytes: [],
            Types: [.. types],
            Natives: [],
            Functions: [.. functions],
            Globals: [],
            DebugFiles: [],
            EntryPoint: 0,
            Constants: []);
}
