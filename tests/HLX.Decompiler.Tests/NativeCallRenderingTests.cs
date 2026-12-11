using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Decompiler.Tests;

/// <summary>
/// A callee whose display name is a dotted native path.
/// <para>
/// The game module has 160 of these. They used to render as a bare <c>?</c>
/// followed by the name, which is a parse error - so the shape of the output was
/// wrong for every native with a package-qualified name, long before any census
/// could see it.
/// </para>
/// </summary>
public class NativeCallRenderingTests
{
    private static string Render(string displayName)
    {
        var registers = ImmutableArray.CreateBuilder<HlType>(4);
        registers.Add(new PrimitiveType(PrimitiveKind.I32));   // r0 destination
        for (int i = 1; i < 4; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));

        var call = new HlInstruction(HlOpcode.Call1, [0, 7, 1], 0);
        var fn = new HlFunction(new FunctionType([], 0), 0, registers.ToImmutable(), [call], [], []);
        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.Void)],
            [], [fn], [], [], 0, []);

        var lowering = new IrLowering(fn, module, new Dictionary<int, string> { [7] = displayName });
        IrStatement? stmt = lowering.Lower(call);

        var printer = new HaxePrinter(new PrintOptions { HaxeSyntax = true, DeclareLocals = true });
        return printer.PrintTo(new AstBlock(stmt is null ? [] : [new AstLeaf(stmt)]))[0].Text;
    }

    [Theory]
    [InlineData("directx.destroy_icon", "Directx.destroy_icon")]
    [InlineData("std.mem_compact", "Std.mem_compact")]
    [InlineData("haxe.io.Bytes.get", "haxe.io.Bytes.get")]
    [InlineData("lib.Maths.sin", "lib.Maths.sin")]
    public void QualifiedNative_KeepsItsPackageAndType(string displayName, string expected) =>
        Assert.Contains(expected, Render(displayName), StringComparison.Ordinal);

    /// <summary>
    /// The HashLink <c>std</c> builtins, and where each lives in Haxe.
    /// </summary>
    /// <remarks>
    /// Falling through to <c>Std.&lt;c name&gt;</c> is not a harmless fallback: it
    /// compiles nowhere, and the failure lands far from its cause. <c>Std.sys_time</c>
    /// is the clearest - 258 sites, and the first error reported in
    /// <c>Const.get_appTime</c> while working on that file. Each case here is one the
    /// table has to answer, because getting it wrong is invisible until a compile.
    /// </remarks>
    [Theory]
    [InlineData("std.math_sqrt", "Math.sqrt")]
    [InlineData("std.string_compare", "StringTools.compare")]
    [InlineData("std.string_hash", "StringTools.hash")]
    [InlineData("std.parse_int", "Std.int")]
    [InlineData("std.alloc_bytes", "haxe.io.Bytes.alloc")]
    [InlineData("std.itos", "Std.string")]
    [InlineData("std.sys_time", "Sys.time")]
    public void StdBuiltin_LandsWhereHaxeHasIt(string displayName, string expected)
    {
        string line = Render(displayName);
        Assert.Contains(expected, line, StringComparison.Ordinal);
        Assert.DoesNotContain("Std." + displayName[4..], line, StringComparison.Ordinal);
    }

    /// <summary>A std builtin with no Haxe spelling keeps the <c>Std</c> fallback.</summary>
    [Fact]
    public void StdBuiltin_WithNoHaxeSpelling_KeepsTheFallback() =>
        Assert.Contains("Std.hi64get", Render("std.hi64get"), StringComparison.Ordinal);

    [Fact]
    public void QualifiedNative_DoesNotRenderAsABareQuestionMark()
    {
        // HashLink prefixes a dynamically-linked native's name with `?`; the prefix
        // is linker metadata, not part of the name, and Haxe will not parse it.
        string line = Render("?directx.destroy_icon");

        Assert.DoesNotContain("?", line, StringComparison.Ordinal);
        Assert.Contains("(tmp1)", line, StringComparison.Ordinal);
    }

    // `String::__alloc__(bytes, length)` is a *private static helper*, not allocation.
// Writing `new String(a, b)` would name a different constructor and fail as a type
// error rather than a missing member — a plausible lie. The accessor is what makes
// the call compile, so its absence is the thing worth pinning.
[Theory]
    [InlineData("String::__alloc__", "String.__alloc__")]
    [InlineData("haxe.io.Bytes::__alloc__", "haxe.io.Bytes.__alloc__")]
    public void AllocProto_KeepsTheRealCallWithAnAccessor(string displayName, string expected) =>
        Assert.Contains($"@:privateAccess {expected}(", Render(displayName), StringComparison.Ordinal);

    [Fact]
    public void AllocProto_IsNotRenderedAsAllocation()
    {
        // hl's String ctor takes a String; __alloc__ takes (hl.Bytes, Int). These are
        // different functions and conflating them would be invisible until a type error.
        Assert.DoesNotContain("new String(", Render("String::__alloc__"), StringComparison.Ordinal);
    }

    // `throw x` lowers to `throw Exception.thrown(x)`. Printing the call names a
    // private static Haxe refuses to read, and hides the value actually thrown.
    [Fact]
    public void ThrownWrapper_UnwrapsToTheThrownValue()
    {
        string line = Render("haxe.Exception::thrown");

        Assert.DoesNotContain("thrown", line, StringComparison.Ordinal);
        Assert.Contains("tmp1", line, StringComparison.Ordinal);
    }

    // HashLink calls a constructor through the static form, pushing the freshly
    // allocated receiver as an ordinary first argument. Rendered as a call it named a
    // member the class never declared - 12,328 sites, the largest single class in the
    // tree. The receiver is not part of what the Haxe source wrote.
    [Fact]
    public void StaticCallToAConstructor_RendersAsAllocation()
    {
        // A void callee whose first register is the very type its name is qualified
        // by: that is an allocation, not a method call.
        string line = RenderConstructor("h3d.VectorImpl::new");

        Assert.Contains("new h3d.VectorImpl(", line, StringComparison.Ordinal);
        Assert.DoesNotContain("field_", line, StringComparison.Ordinal);
        Assert.DoesNotContain("alloc(", line, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticCallToAConstructor_DropsTheReceiverArgument()
    {
        // Four operands are pushed for a three-argument constructor. Keeping the
        // receiver would be an arity error at every one of those sites.
        string line = RenderConstructor("h3d.VectorImpl::new");

        Assert.Contains("new h3d.VectorImpl(tmp2, tmp3, tmp4)", line, StringComparison.Ordinal);
    }

    // A void static that merely takes its owner as the first register used to be read
    // as an allocation, because the callee's *name* is unrecoverable for the impl
    // classes where this matters - it resolves to `field[4]`. 57 sites in this build.
    // The discriminator is now the companion's binding table rather than the shape.
    [Fact]
    public void StaticCallToAVoidStaticIsNotAnAllocation()
    {
        // The case the old shape-only test could not tell apart: a void static that
        // takes its owner first. `ConstLoader.reloadConsts(root, name, refs, safe)`
        // does exactly this, and was rendered `new ConstLoader(...)`, which does not
        // compile. What separates it from a constructor is the companion's binding
        // table - the fixture below binds nothing to this findex.
        string line = RenderConstructor("h3d.VectorImpl::alloc", bound: false);

        Assert.DoesNotContain("new h3d.VectorImpl(", line, StringComparison.Ordinal);
        Assert.Contains("h3d.VectorImpl.alloc(", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// Renders a <c>Call4</c> to a void function whose first register is the class it
    /// is qualified by - HashLink's encoding of <c>new T(a, b, c)</c>, which pushes
    /// four operands for a three-argument constructor.
    /// </summary>
    /// <param name="bound">
    /// Whether the companion's binding table reaches this findex, which is what makes
    /// the callee a constructor rather than an ordinary void static.
    /// </param>
    private static string RenderConstructor(string displayName, bool bound = true)
    {
        var owner = new ObjectType("h3d.VectorImpl", null, 0, [], [], [], false);
        var registers = ImmutableArray.CreateBuilder<HlType>(5);
        registers.Add(owner);                                        // r0 the receiver
        for (int i = 1; i < 5; i++) registers.Add(new PrimitiveType(PrimitiveKind.I32));

        var call = new HlInstruction(HlOpcode.Call4, [0, 7, 1, 2, 3, 4], 0);
        // FunctionIndex must match the call target: the allocator is looked up by the
        // findex the operand carries, not by position in the module's list.
        var fn = new HlFunction(
            new FunctionType([0, 1, 2, 3], 5), 7, registers.ToImmutable(), [call], [], []);

        // The companion is what carries a class's statics and its constructor. A
        // real module always has one; without it nothing is a constructor.
        var companion = new ObjectType(
            "h3d.$VectorImpl", null, 0, [],
            [], bound ? [new HlBinding(4, 7)] : [], false);

        // Type 0 is the owner, 1-4 the operands, 5 void, 6 the companion.
        var module = new HlModule(new HlHeader(4, HlFeatureFlags.None), [], [], [], [],
            [owner, new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32),
             new PrimitiveType(PrimitiveKind.I32), new PrimitiveType(PrimitiveKind.I32),
             new PrimitiveType(PrimitiveKind.Void), companion],
            [], [fn], [], [], 0, []);

        var lowering = new IrLowering(fn, module, new Dictionary<int, string> { [7] = displayName });
        IrStatement? stmt = lowering.Lower(call);

        var printer = new HaxePrinter(new PrintOptions { HaxeSyntax = true, DeclareLocals = true });
        return printer.PrintTo(new AstBlock(stmt is null ? [] : [new AstLeaf(stmt)]))[0].Text;
    }
}