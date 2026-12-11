using System.Collections.Immutable;
using System.IO;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Core.Tests;

public class HlWriterTests
{
    private static readonly string FixturePath =
        Path.Combine(AppContext.BaseDirectory, "fixtures", "hlboot.dat");

    private static byte[] FixtureBytes() => File.ReadAllBytes(FixturePath);

    private static HlModule LoadFixture()
    {
        using var fs = File.OpenRead(FixturePath);
        return HlReader.Read(fs);
    }

    // The model records implement structural equality (see HlEquality), and
    // ImmutableArray<T> is compared element-wise by HlEquality.SeqEqual, so plain
    // Assert.Equal works throughout - no per-type comparers needed.
    private static void AssertSequenceEqual<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual, string what)
    {
        Assert.True(expected.Count == actual.Count,
            $"{what}: expected {expected.Count} items, got {actual.Count}");
        for (int i = 0; i < expected.Count; i++)
            Assert.True(EqualityComparer<T>.Default.Equals(expected[i], actual[i]),
                $"{what}[{i}]: expected {expected[i]}, got {actual[i]}");
    }

    private static void AssertBytesEqual(byte[] expected, byte[] actual)
    {
        if (expected.AsSpan().SequenceEqual(actual)) return;

        int limit = Math.Min(expected.Length, actual.Length);
        int at = 0;
        while (at < limit && expected[at] == actual[at]) at++;

        int from = Math.Max(0, at - 8);
        Assert.Fail(
            $"Round trip differs at byte {at} (expected {expected.Length} bytes, got {actual.Length})." +
            $"\n  expected: {Convert.ToHexString(expected.AsSpan(from, Math.Min(32, expected.Length - from)))}" +
            $"\n  actual:   {Convert.ToHexString(actual.AsSpan(from, Math.Min(32, actual.Length - from)))}");
    }

    [Fact]
    public void Fixture_RoundTripsByteForByte()
    {
        byte[] original = FixtureBytes();
        HlModule module = LoadFixture();

        AssertBytesEqual(original, HlWriter.ToBytes(module));
    }

    [Fact]
    public void RoundTrippedModule_IsStructurallyIdentical()
    {
        HlModule first = LoadFixture();
        HlModule second = HlReader.Read(new MemoryStream(HlWriter.ToBytes(first)));

        Assert.Equal(first.Header.Version, second.Header.Version);
        Assert.Equal(first.Header.RawFlags, second.Header.RawFlags);
        Assert.Equal(first.EntryPoint, second.EntryPoint);
        AssertSequenceEqual(first.Ints, second.Ints, "Ints");
        AssertSequenceEqual(first.Floats, second.Floats, "Floats");
        AssertSequenceEqual(first.Strings, second.Strings, "Strings");
        AssertSequenceEqual(first.Types, second.Types, "Types");
        AssertSequenceEqual(first.Natives, second.Natives, "Natives");
        AssertSequenceEqual(first.Globals, second.Globals, "Globals");
        AssertSequenceEqual(first.DebugFiles, second.DebugFiles, "DebugFiles");
        AssertSequenceEqual(first.Constants, second.Constants, "Constants");
        Assert.Equal(first.Functions.Length, second.Functions.Length);

        for (int i = 0; i < first.Functions.Length; i++)
        {
            HlFunction a = first.Functions[i];
            HlFunction b = second.Functions[i];
            Assert.True(TypeEquals(a.Type, b.Type), $"f{i}.Type differs");
            Assert.Equal(a.Instructions.Length, b.Instructions.Length);
            AssertSequenceEqual(a.Registers, b.Registers, $"f{i}.Registers");
            AssertSequenceEqual(a.DebugInfo, b.DebugInfo, $"f{i}.DebugInfo");
            AssertSequenceEqual(a.Assigns, b.Assigns, $"f{i}.Assigns");
            AssertSequenceEqual(a.Instructions, b.Instructions, $"f{i}.Instructions");
        }
    }

    // --- equality ------------------------------------------------------------
    //
    // These guard the fix for the bug that motivated it: records holding an
    // ImmutableArray compare by backing-array reference unless equality is
    // overridden, which silently breaks Contains/Distinct/dictionary keys.

    [Fact]
    public void ObjectType_WithSameContent_ButDistinctArrays_IsEqual()
    {
        var a = new ObjectType("Klass", null, 0,
            [new HlField("x", 0)],
            [new HlProto("m", 1, -1)],
            [new HlBinding(0, 1)]);
        var b = new ObjectType("Klass", null, 0,
            [new HlField("x", 0)],
            [new HlProto("m", 1, -1)],
            [new HlBinding(0, 1)]);

        Assert.NotSame(a.Fields, b.Fields);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a == b);
    }

    [Fact]
    public void ObjectType_DifferingInAnyMember_IsNotEqual()
    {
        ObjectType Make(string name, int field, string proto, int protoIndex) =>
            new(name, null, 0, [new HlField("x", field)], [new HlProto(proto, 1, protoIndex)], []);

        Assert.NotEqual(Make("A", 0, "m", -1), Make("B", 0, "m", -1));
        Assert.NotEqual(Make("A", 0, "m", -1), Make("A", 1, "m", -1));
        Assert.NotEqual(Make("A", 0, "m", -1), Make("A", 0, "n", -1));
        Assert.NotEqual(Make("A", 0, "m", -1), Make("A", 0, "m", 0));
    }

    [Fact]
    public void FunctionType_SameSignature_IsEqual()
    {
        var a = new FunctionType([0, 1], 2);
        var b = new FunctionType([0, 1], 2);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, new FunctionType([1, 0], 2));
        Assert.NotEqual(a, new FunctionType([0, 1], 3));
        Assert.NotEqual(a, new FunctionType([0, 1], 2, IsMethod: true));
    }

    [Fact]
    public void EnumType_SameConstructs_IsEqual()
    {
        var a = new EnumType("E", 1, [new HlEnumConstruct("A", []), new HlEnumConstruct("B", [0])]);
        var b = new EnumType("E", 1, [new HlEnumConstruct("A", []), new HlEnumConstruct("B", [0])]);

        Assert.Equal(a, b);
        Assert.NotEqual(a, new EnumType("E", 1, [new HlEnumConstruct("A", []), new HlEnumConstruct("B", [1])]));
    }

    [Fact]
    public void VirtualType_SameFields_IsEqual()
    {
        Assert.Equal(
            new VirtualType([new HlField("x", 0)]),
            new VirtualType([new HlField("x", 0)]));
    }

    [Fact]
    public void Types_SurviveDictionaryKeyingAndDistinct()
    {
        var a = new ObjectType("Klass", null, 0, [new HlField("x", 0)], [], []);
        var b = new ObjectType("Klass", null, 0, [new HlField("x", 0)], [], []);

        var map = new Dictionary<HlType, int> { [a] = 1 };
        Assert.True(map.ContainsKey(b));
        Assert.Single(new[] { a, b }.Distinct());
    }

    // The assigns table is the input to variable-name recovery, so it has to
    // survive a round trip exactly - the reader used to discard it outright.
    [Fact]
    public void Fixture_RetainsLocalVariableNames()
    {
        HlModule m = LoadFixture();

        var assigns = m.Functions.SelectMany(f => f.Assigns).ToList();
        Assert.NotEmpty(assigns);

        foreach (HlAssign a in assigns)
            Assert.InRange(a.NameIndex, 0, m.Strings.Length - 1);

        // A positive position indexes Instructions[Position - 1]; anything <= 0
        // is the "no assignment site" marker, so it must not index anything.
        foreach (HlFunction f in m.Functions)
        {
            foreach (HlAssign a in f.Assigns)
            {
                if (a.Position > 0)
                    Assert.True(a.Position - 1 < f.Instructions.Length,
                        $"assign at position {a.Position} is past the end of a " +
                        $"{f.Instructions.Length}-instruction function");
            }
        }

        // Both markers occur in practice: parameters report 0, locals the
        // optimizer folded away report -1.
        Assert.Contains(assigns, a => a.Position == 0);
        Assert.Contains(assigns, a => a.Position < 0);
        Assert.Contains(assigns, a => m.Strings[a.NameIndex] == "m");
    }

    [Fact]
    public void ConstantsTable_IsRetained()
    {
        HlModule m = LoadFixture();
        Assert.NotEmpty(m.Constants);
        Assert.All(m.Constants, c => Assert.InRange(c.GlobalIndex, 0, m.Globals.Length - 1));
    }

    private static bool TypeEquals(HlType a, HlType b) => a.GetType() == b.GetType() && a.Equals(b);

    // --- v5 (bytes pool) and v6 (extra assign field) -------------------------
    //
    // haxe -hl emits bytecode v4, so these versions can't be produced locally.
    // The modules are hand-encoded instead, which also means the reader is
    // checked against bytes it did not write.

    private static HlModule SyntheticModule(int version, bool withBytes, bool withDebug)
    {
        var ints = ImmutableArray.Create(7, -3, 0);
        var floats = ImmutableArray.Create(1.5, -0.25);
        var strings = ImmutableArray.Create("Alpha", "beta", "gamma", "file.hx", "x", "get", "std", "lib_alpha");
        var bytes = withBytes
            ? ImmutableArray.Create(new byte[] { 1, 2, 3 }, Array.Empty<byte>(), new byte[] { 9 })
            : ImmutableArray.Create<byte[]>();

        var types = ImmutableArray.Create<HlType>(
            new PrimitiveType(PrimitiveKind.I32),
            new PrimitiveType(PrimitiveKind.F64),
            new FunctionType(ImmutableArray.Create(0, 1), 1),
            new ObjectType("Alpha", null, 0,
                ImmutableArray.Create(new HlField("x", 0)),
                ImmutableArray.Create(new HlProto("get", 1, -1)),
                ImmutableArray.Create<HlBinding>()),
            new EnumType("beta", 0,
                ImmutableArray.Create(
                    new HlEnumConstruct("gamma", ImmutableArray.Create<int>()),
                    new HlEnumConstruct("gamma", ImmutableArray.Create(0))
                    {
                        ParamNames = version >= 7 ? ImmutableArray.Create(0) : ImmutableArray<int>.Empty,
                    })),
            new VirtualType(ImmutableArray.Create(new HlField("x", 0))),
            new AbstractType("file.hx"));

        var natives = ImmutableArray.Create(
            new HlNative("std", "lib_alpha", (FunctionType)types[2], 0));

        var instructions = ImmutableArray.Create(
            new HlInstruction(HlOpcode.Int, ImmutableArray.Create(0, 0), 0),
            new HlInstruction(HlOpcode.Add, ImmutableArray.Create(1, 0, 1), 1),
            // Variable-arity tail: dst, target, argCount, args...
            new HlInstruction(HlOpcode.CallN, ImmutableArray.Create(2, 0, 1, 0), 2),
            // Switch tail: src, caseCount, offsets..., default
            new HlInstruction(HlOpcode.Switch, ImmutableArray.Create(0, 1, 4, 2), 3),
            // Negative operand, to exercise the signed index encoding.
            new HlInstruction(HlOpcode.JFalse, ImmutableArray.Create(0, -300), 4),
            new HlInstruction(HlOpcode.Ret, ImmutableArray.Create(1), 5));

        var debug = withDebug
            ? ImmutableArray.Create(
                new HlDebugInfo(0, 1), new HlDebugInfo(0, 1), new HlDebugInfo(0, 1),
                new HlDebugInfo(0, 40), new HlDebugInfo(0, 41), new HlDebugInfo(0, 41))
            : ImmutableArray<HlDebugInfo>.Empty;

        var assigns = withDebug
            ? ImmutableArray.Create(
                new HlAssign(0, 1, version >= 6 ? 1 : 0),
                new HlAssign(1, 3, 0))
            : ImmutableArray<HlAssign>.Empty;

        var functions = ImmutableArray.Create(
            new HlFunction((FunctionType)types[2], 1,
                ImmutableArray.Create<HlType>(types[0], types[1], types[1]),
                instructions, debug, assigns)
            {
                LocalNameIndex = version >= 7 ? 0 : -1,
            });

        return new HlModule(
            new HlHeader(version, withDebug ? HlFeatureFlags.HasDebugInfo : HlFeatureFlags.None)
            {
                RawFlags = withDebug ? 1 : 0,
                BuildId = version >= 7
                    ? [.. Enumerable.Range(0, 16).Select(i => (byte)i)]
                    : ImmutableArray<byte>.Empty,
            },
            ints, floats, strings, bytes, types, natives, functions,
            ImmutableArray.Create(0, 1, 3, 4), ImmutableArray.Create("file.hx"), 0,
            ImmutableArray.Create(
                new HlConstant(0, ImmutableArray.Create(3, 4)),
                new HlConstant(1, ImmutableArray.Create<int>())));
    }

    [Theory]
    [InlineData(4, false, true)]
    [InlineData(5, true, true)]
    [InlineData(6, true, true)]
    [InlineData(7, true, true)]
    [InlineData(7, false, false)]
    [InlineData(5, true, false)]
    [InlineData(6, false, false)]
    public void SyntheticModule_RoundTrips(int version, bool withBytes, bool withDebug)
    {
        HlModule original = SyntheticModule(version, withBytes, withDebug);

        byte[] bytes = HlWriter.ToBytes(original);
        HlModule reread = HlReader.Read(new MemoryStream(bytes));

        Assert.Equal(original.Header.Version, reread.Header.Version);
        Assert.Equal(original.Header.RawFlags, reread.Header.RawFlags);
        AssertSequenceEqual(original.Header.BuildId, reread.Header.BuildId, "BuildId");
        // FileSize is computed on write, so the reread header is the authority.
        Assert.Equal(version >= 7 ? bytes.Length : 0, reread.Header.FileSize);
        Assert.Equal(original.Functions[0].LocalNameIndex, reread.Functions[0].LocalNameIndex);
        AssertSequenceEqual(original.Strings, reread.Strings, "Strings");
        AssertSequenceEqual(original.Ints, reread.Ints, "Ints");
        AssertSequenceEqual(original.Floats, reread.Floats, "Floats");
        Assert.Equal(original.Bytes.Length, reread.Bytes.Length);
        for (int i = 0; i < original.Bytes.Length; i++)
            Assert.Equal(original.Bytes[i], reread.Bytes[i]);
        AssertSequenceEqual(original.Types, reread.Types, "Types");
        AssertSequenceEqual(original.Constants, reread.Constants, "Constants");
        AssertSequenceEqual(original.Globals, reread.Globals, "Globals");
        AssertSequenceEqual(original.Functions[0].Assigns, reread.Functions[0].Assigns, "Assigns");
        AssertSequenceEqual(original.Functions[0].DebugInfo, reread.Functions[0].DebugInfo, "DebugInfo");
        AssertSequenceEqual(original.Functions[0].Instructions, reread.Functions[0].Instructions, "Instructions");
    }

    // Writing is idempotent: re-serializing a reread module must not drift.
    [Fact]
    public void V7_RetainsHeaderBuildId_EnumParamNames_AndFunctionLocalName()
    {
        byte[] bytes = HlWriter.ToBytes(SyntheticModule(7, true, true));
        HlModule m = HlReader.Read(new MemoryStream(bytes));

        Assert.Equal(bytes.Length, m.Header.FileSize);
        Assert.Equal(16, m.Header.BuildId.Length);

        var e = Assert.IsType<EnumType>(m.Types[4]);
        Assert.Empty(e.Constructs[0].ParamNames);
        Assert.Equal([0], e.Constructs[1].ParamNames.ToArray());

        Assert.Equal(0, m.Functions[0].LocalNameIndex);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void SecondRoundTrip_ProducesIdenticalBytes(int version)
    {
        byte[] first = HlWriter.ToBytes(SyntheticModule(version, true, true));
        HlModule reread = HlReader.Read(new MemoryStream(first));

        AssertBytesEqual(first, HlWriter.ToBytes(reread));
    }
}