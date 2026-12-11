namespace HLX.Decompiler;

/// <summary>
/// Recognises the call sequences Haxe's standard library compiles down to, so the
/// decompiler prints the operator the programmer wrote instead of the internals.
/// </summary>
/// <remarks>
/// <para>
/// Haxe lowers `a + b` on strings to a call to <c>String::__add__</c>, and stringifying
/// a number to <c>std.itos(x, new Ref(x))</c>. Both are far more common than anything
/// else in a real module - in one game build, string concatenation alone accounted for
/// more call sites than the next twenty callees combined - so recognising them is the
/// single largest readability win available.
/// </para>
/// <para>
/// Matched by resolved function <em>name</em>, never by findex: indices are assigned by
/// the compiler and differ between builds, whereas the names are stable.
/// </para>
/// </remarks>
internal static class Idioms
{
    /// <summary>
    /// Replaces a call to a recognised stdlib entry point, or returns null to leave it
    /// as an ordinary call. <paramref name="args"/> is the call's argument list.
    /// </summary>
    public static IrExpr? Resolve(string calleeName, ImmutableArray<IrExpr> args)
    {
        switch (calleeName)
        {
            // String concatenation: String::__add__(a, b) is exactly `a + b`.
            case "String::__add__" or "hl.types.StringBuf::__add__":
                return args.Length == 2 ? new BinaryExpr(BinaryOp.Add, args[0], args[1]) : null;

            // Stringifying an int or a float. The second argument is the Ref the VM
            // needs to hand back a boxed value; it is an implementation detail.
            case "std.itos" or "std.ftos" or "std.itos_bool" or "std.uitos":
                return args.Length >= 1 ? new StdStringifyExpr(args[0]) : null;

            // `new haxe.io.Bytes(b, len)` is the runtime's own construction path, and
            // its constructor is private: `function new(b:hl.Bytes, length:Int)`. The
            // public entry point is `Bytes.alloc(length)`, which allocates *zeroed*
            // storage and cannot express the wrap an existing buffer. The argument
            // count keeps them apart - `alloc` takes one - so the two-argument form is
            // unambiguously the private constructor, and `@:privateAccess` is what
            // makes naming it legal.
            case "haxe.io.Bytes::new" or "haxe.io.Bytes::__new__" or "Bytes::new":
                return args.Length == 2
                    ? new PrivateAccessExpr("haxe.io.Bytes.new", args)
                    : null;

            // `throw x` is lowered to `throw Exception.thrown(x)`. `thrown` unwraps a
            // haxe.Exception to its native pointer and boxes anything else in a
            // ValueException - all VM plumbing, and private, so emitting the call
            // both obscures the throw and names a field Haxe refuses to let us read.
            // The value the programmer threw is the argument.
            case "haxe.Exception::thrown" or "Exception::thrown":
                return args.Length == 1 ? args[0] : null;

            // Every class carries a hidden `__alloc__` proto that runs the field
            // initialisers. It is the lowering of `new`, so print `new`.
            default:
                return AllocOf(calleeName, args)
                    ?? ReceiverMoved(calleeName, args);
        }
    }

    /// <summary>
    /// Collection methods whose Haxe form is <c>receiver.method(args)</c> but whose
    /// bytecode form is <c>Type.method(receiver, args)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The hl stdlib declares these as *instance* methods — <c>StringMap.get</c> takes
    /// one parameter — while the bytecode reaches them through a static call carrying
    /// the receiver as the first argument. Written out as the static call it was
    /// "Too many arguments" at roughly 3,880 sites.
    /// </para>
    /// <para>
    /// The discriminator is the argument count: a call carrying exactly one more
    /// argument than Haxe declares has the receiver in it. A call with the declared
    /// arity is a genuine static of that name and is left alone.
    /// </para>
    /// </remarks>
    private static readonly Dictionary<string, int> ReceiverMethods = new(StringComparer.Ordinal)
    {
        ["haxe.ds.StringMap::get"] = 1, ["haxe.ds.StringMap::exists"] = 1,
        ["haxe.ds.StringMap::remove"] = 1, ["haxe.ds.StringMap::keys"] = 0,
        ["haxe.ds.StringMap::iterator"] = 0, ["haxe.ds.StringMap::copy"] = 0,
        ["haxe.ds.StringMap::toArray"] = 0, ["haxe.ds.StringMap::clear"] = 0,
        ["haxe.ds.StringMap::set"] = 2,
        ["haxe.ds.IntMap::get"] = 1, ["haxe.ds.IntMap::exists"] = 1,
        ["haxe.ds.IntMap::remove"] = 1, ["haxe.ds.IntMap::keys"] = 0,
        ["haxe.ds.IntMap::iterator"] = 0, ["haxe.ds.IntMap::copy"] = 0,
        ["haxe.ds.IntMap::toArray"] = 0, ["haxe.ds.IntMap::clear"] = 0,
        ["haxe.ds.IntMap::set"] = 2,
        ["haxe.ds.ObjectMap::get"] = 1, ["haxe.ds.ObjectMap::exists"] = 1,
        ["haxe.ds.ObjectMap::remove"] = 1, ["haxe.ds.ObjectMap::keys"] = 0,
        ["haxe.ds.ObjectMap::iterator"] = 0, ["haxe.ds.ObjectMap::copy"] = 0,
        ["haxe.ds.ObjectMap::toArray"] = 0, ["haxe.ds.ObjectMap::clear"] = 0,
        ["haxe.ds.ObjectMap::set"] = 2,

        ["haxe.ds.BalancedTree::get"] = 1, ["haxe.ds.BalancedTree::set"] = 2,
        ["haxe.ds.BalancedTree::remove"] = 1, ["haxe.ds.BalancedTree::exists"] = 1,
        ["haxe.ds.BalancedTree::keys"] = 0, ["haxe.ds.BalancedTree::clear"] = 0,
        ["haxe.ds.BalancedTree::iterator"] = 0,
        ["haxe.ds.BalancedTree::keyValueIterator"] = 0,

        ["haxe.ds.List::add"] = 1, ["haxe.ds.List::push"] = 1,
        ["haxe.ds.List::first"] = 0, ["haxe.ds.List::last"] = 0,
        ["haxe.ds.List::pop"] = 0, ["haxe.ds.List::isEmpty"] = 0,
        ["haxe.ds.List::clear"] = 0,

        // `ArraySort.sort` is deliberately absent: it is a genuine two-argument
        // static in the stdlib, so moving its receiver would break a correct call.
        // That is the check working - the arity test alone would have moved it too.
    };

    /// <summary>
    /// Moves the receiver out of the argument list, turning
    /// <c>Type.method(receiver, args)</c> into <c>receiver.method(args)</c>.
    /// </summary>
    private static IrExpr? ReceiverMoved(string calleeName, ImmutableArray<IrExpr> args)
    {
        // Keys are the *unresolved* callee spelling, which separates the owner from the
        // member with `::` (`haxe.ds.StringMap::get`). The printer turns that into a
        // dot later; keying on a dotted name matched nothing, and the whole table
        // sat dead while the unit test - which called the method directly with the
        // dotted form - passed the whole time. The trace that found it is one line.
        if (!ReceiverMethods.TryGetValue(calleeName, out int arity)) return null;
        if (args.Length != arity + 1) return null;

        return new ReceiverCallExpr(
            args[0],
            // `haxe.ds.StringMap::get` - the owner and the member are separated by `::`, while
        // the package and the class are separated by `.`. The method name is what
        // follows the `::`.
        calleeName[(calleeName.LastIndexOf("::", StringComparison.Ordinal) + 2)..],
            args.Slice(1, args.Length - 1));
    }

    /// <summary>
    /// Recognises <c>Type::__alloc__(args)</c> and renders the call the way Haxe
    /// spells it: <c>@:privateAccess Type.__alloc__(args)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is <em>not</em> <c>new Type(args)</c>, and guessing that is worse than
    /// leaving the call alone: on hl, <c>String::__alloc__(bytes, length)</c> is a
    /// private static that builds a string from UTF-16 bytes, and
    /// <c>new String(a, b)</c> names a different constructor outright — a plausible
    /// lie that fails as a type error rather than as a missing member.
    /// </para>
    /// <para>
    /// The accessor is required. Without it Haxe refuses the call ("Cannot access
    /// private field __alloc__"); with it the call compiles, verified against the
    /// hl stdlib's own definition at <c>String.hx:219</c>.
    /// </para>
    /// </remarks>
    private static IrExpr? AllocOf(string calleeName, ImmutableArray<IrExpr> args)
    {
        const string Suffix = "::__alloc__";
        if (!calleeName.EndsWith(Suffix, StringComparison.Ordinal)) return null;

        string owner = calleeName[..^Suffix.Length];
        if (owner.Length == 0) return null;

        return new CallExpr(
            new StaticFuncRef(-1, $"@:privateAccess {calleeName}"), args);
    }
}

/// <summary>
/// <c>receiver.method(args)</c>, recovered from a static call that carried the
/// receiver as its first argument.
/// </summary>
/// <remarks>
/// Not a <see cref="MethodRef"/>: that resolves a proto slot against the receiver's
/// type, and there is no slot here — the method's identity came from the callee's
/// name. A distinct node keeps that distinction visible rather than pretending a
/// slot lookup happened.
/// </remarks>
public sealed record ReceiverCallExpr(IrExpr Receiver, string Method, ImmutableArray<IrExpr> Args) : IrExpr;

/// <summary>
/// <c>Std.string(x)</c>. A named node rather than a raw call so the printer can render
/// it as the call it is.
/// </summary>
public sealed record StdStringifyExpr(IrExpr Value) : IrExpr;

/// <summary>
/// A call to a private member, written with <c>@:privateAccess</c>.
/// </summary>
/// <remarks>
/// Haxe enforces visibility at compile time, so naming a private member from
/// another package is an error. The accessor is the only spelling that compiles,
/// and it is used here where the runtime genuinely exposes the member and no public
/// form says the same thing.
/// </remarks>
public sealed record PrivateAccessExpr(string Path, ImmutableArray<IrExpr> Args) : IrExpr;