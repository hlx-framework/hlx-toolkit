namespace HLX.Analysis;

public static class GraphBuilder
{
    public static ControlFlowGraph Build(HlFunction function)
    {
        if (function.Instructions.IsEmpty)
            return new ControlFlowGraph(function, [], [], 0);

        int count = function.Instructions.Length;

        // Leaders: offset 0, jump/switch targets, and the instruction after any
        // instruction with a successor edge (edge generation below only looks
        // at each block's last instruction).
        var leaders = new SortedSet<int> { 0 };
        foreach (var instr in function.Instructions)
        {
            var shape = ControlFlowClassifier.Classify(instr);
            foreach (var (target, _, _) in shape.Successors)
                if ((uint)target < (uint)count) leaders.Add(target);
            bool endsBlock = !shape.FallsThrough || shape.Successors.Length > 0;
            if (endsBlock && instr.Offset + 1 < count)
                leaders.Add(instr.Offset + 1);
        }

        var leaderList = leaders.ToImmutableArray();
        var blocksBuilder = ImmutableArray.CreateBuilder<BasicBlock>(leaderList.Length);
        for (int i = 0; i < leaderList.Length; i++)
        {
            int start = leaderList[i];
            int end = i + 1 < leaderList.Length ? leaderList[i + 1] : count;
            blocksBuilder.Add(new BasicBlock(i, start, end, Slice(function.Instructions, start, end)));
        }
        var blocks = blocksBuilder.ToImmutable();

        var blockByOffset = new Dictionary<int, int>();
        foreach (var b in blocks)
            for (int o = b.Start; o < b.End; o++)
                blockByOffset[o] = b.Id;

        var edges = ImmutableArray.CreateBuilder<CfgEdge>();
        foreach (var block in blocks)
        {
            var last = block.Instructions[^1];
            var shape = ControlFlowClassifier.Classify(last);

            foreach (var (target, kind, caseValue) in shape.Successors)
            {
                // Same bound as the leader scan above: a target past the end of the
                // array was never made a leader, so it has no block to point at.
                if ((uint)target >= (uint)count)
                {
                    // A switch is the exception. HashLink always stores a default
                    // offset and writes one past the end of the function when the
                    // source had no `default:` clause - a sentinel, not a target.
                    //
                    // The runtime falls through to the next instruction for any
                    // value outside the case table anyway, and that path is real
                    // code: `Const.get` switches on an enum read out of a data file
                    // and throws `"Invalid constant value: "` for anything it does
                    // not recognise. Dropping the edge left that block with no
                    // predecessor, so the structurer never visited it and the whole
                    // tail of the function was dumped as commented-out gotos - and
                    // since a commented `goto` is not a jump, the emitted code ran
                    // the wrong branch and said nothing.
                    if (kind == EdgeKind.SwitchDefault && block.End < count)
                        edges.Add(new CfgEdge(block.Id, blockByOffset[block.End],
                            EdgeKind.SwitchDefault, null));
                    continue;
                }

                edges.Add(new CfgEdge(block.Id, blockByOffset[target], kind, caseValue));
            }

            if (shape.FallsThrough && block.End < count)
                edges.Add(new CfgEdge(block.Id, blockByOffset[block.End], EdgeKind.Fallthrough));
        }

        int entryId = blockByOffset[0];
        return new ControlFlowGraph(function, blocks, edges.ToImmutable(), entryId);
    }

    private static ImmutableArray<HlInstruction> Slice(ImmutableArray<HlInstruction> all, int start, int end)
    {
        var builder = ImmutableArray.CreateBuilder<HlInstruction>(end - start);
        for (int i = start; i < end; i++) builder.Add(all[i]);
        return builder.MoveToImmutable();
    }
}
