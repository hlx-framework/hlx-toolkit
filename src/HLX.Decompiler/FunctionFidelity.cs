namespace HLX.Decompiler;

/// <summary>
/// How much of a function's bytecode reached the emitted source.
/// </summary>
/// <remarks>
/// <para>
/// The error census answers "does this compile", which is a proxy. This answers the
/// question the project actually cares about — <em>did anything get thrown
/// away</em> — and it is the only measure that catches the silent losses. A block
/// the structurer cannot reach, a call result replaced by <c>null</c>, a
/// constructor's arguments assigned to a <c>Void</c> register: each of those
/// compiles cleanly and each is wrong.
/// </para>
/// <para>
/// <b>What counts as loss.</b> Only an instruction the lowering turned into
/// <em>nothing at all</em> — no statement, no inlined value. An instruction whose
/// value was fused into its consumer's expression produces no statement and loses
/// nothing; counting that as loss, which the first version of this did, reported
/// 64,091 "lost assignments" when most of them were definitions correctly inlined.
/// </para>
/// <para>
/// <b>What it cannot see.</b> A statement can be present and still wrong:
/// <c>tmp9 = id</c> stands in for a branch the source guarded. That class needs the
/// module recompiled and compared, which is the real oracle and is not built. So
/// this is a floor on the loss, not a measure of it — a clean report here means
/// "nothing was dropped", never "this function is correct".
/// </para>
/// </remarks>
public sealed class FunctionFidelity
{
    public required int FunctionIndex { get; init; }
    public required string Name { get; init; }

    public required int Instructions { get; init; }

    /// <summary>Instructions that produced a statement.</summary>
    public required int Emitted { get; init; }

    /// <summary>Instructions whose value was inlined into a consumer's expression.</summary>
    public required int Fused { get; init; }

    /// <summary>Instructions that lowered to nothing, because the CFG carries them.</summary>
    /// <remarks>
    /// Jumps, switches and trap markers. Not loss: <c>AstBuilder</c> rebuilds them as
    /// if/while/switch/try from the graph. Counting them as loss reported
    /// <c>hxsl.Dce::mapExpr</c> at 2,459 lost when 2,224 are simply branches.
    /// </remarks>
    public required int Structural { get; init; }

    /// <summary>Instructions that lowered to nothing with nothing standing in for them.</summary>
    public required int LostCount { get; init; }

    /// <summary>Blocks the structurer could not reach, dumped as a flat label/goto tail.</summary>
    public required int UnvisitedRegions { get; init; }

    /// <summary>
    /// Of those, how many something outside the dump can still reach.
    /// </summary>
    /// <remarks>
    /// This is the number that matters. A commented <c>goto</c> is not a jump, so a
    /// missed block that nothing else reaches is dead code either way - harmless, and
    /// only noise in the output. One that a structured branch points into is code the
    /// reader will run past, which is a silent behaviour change.
    /// <para>
    /// Reachability is computed from the CFG, so it does not depend on the structurer
    /// having been right about anything.
    /// </para>
    /// </remarks>
    public required int LiveUnvisited { get; init; }

    /// <summary>Lines of code the printer actually emitted.</summary>
    public required int PrintedLines { get; init; }

    /// <summary>Instructions represented by nothing.</summary>
    public int Lost => LostCount;

    /// <summary>A single number, for ranking. Loss dominates.</summary>
    public int Score => Lost * 100 + LiveUnvisited * 10 + UnvisitedRegions;

    public override string ToString() =>
        $"{Name,-46} instrs={Instructions,5} emitted={Emitted,5} fused={Fused,5} "
        + $"cfg={Structural,5} LOST={Lost,4} unreach={UnvisitedRegions,3} LIVE={LiveUnvisited,3} printed={PrintedLines,5}";
}