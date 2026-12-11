using System.IO;
using HLX.Analysis;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Analysis.Tests;

public class ControlFlowGraphTests
{
    private static readonly string FixturePath =
        Path.Combine(AppContext.BaseDirectory, "fixtures", "hlboot.dat");

    private static HlModule LoadFixture()
    {
        using var fs = File.OpenRead(FixturePath);
        return HlReader.Read(fs);
    }

    [Fact]
    public void Build_AllInstructionsCoveredExactlyOnce()
    {
        var m = LoadFixture();
        foreach (var fn in m.Functions)
        {
            var cfg = GraphBuilder.Build(fn);
            var covered = new bool[fn.Instructions.Length];
            foreach (var block in cfg.Blocks)
            {
                for (int o = block.Start; o < block.End; o++)
                {
                    Assert.False(covered[o], $"fn#{fn.FunctionIndex} offset {o} covered by more than one block");
                    covered[o] = true;
                }
            }
            Assert.All(covered, c => Assert.True(c));
        }
    }

    [Fact]
    public void Build_EveryNonEntryBlockHasAtLeastOnePredecessor()
    {
        var m = LoadFixture();
        foreach (var fn in m.Functions)
        {
            var cfg = GraphBuilder.Build(fn);
            foreach (var block in cfg.Blocks)
            {
                if (block.Id == cfg.EntryBlockId) continue;
                Assert.True(cfg.Predecessors(block.Id).Length > 0,
                    $"fn#{fn.FunctionIndex} block {block.Id} (offset {block.Start}) has no predecessors");
            }
        }
    }

    /// <summary>
/// A switch always has a default edge, even when the bytecode stores none.
/// </summary>
/// <remarks>
/// HashLink always stores a default offset and writes one past the end of the
/// function when the source had no <c>default:</c> clause. That sentinel used to be
/// dropped as out of range, taking the fallthrough edge with it — and the
/// fallthrough is real code, because the runtime takes it for any value outside the
/// case table.
/// <para>
/// <c>Const.get</c> switches on an enum read out of a data file and throws
/// <c>"Invalid constant value: "</c> for anything unrecognised. Losing that edge
/// left the throw block with no predecessor, the structurer never visited it, and
/// the whole tail was dumped as commented-out <c>goto</c>s. Haxe has no
/// <c>goto</c>, so they print as comments and the jump vanishes: the emitted code ran
/// <c>tmp9 = id</c> unconditionally, where the bytecode branches on
/// <c>id != null</c>.
/// </para>
/// <para>
/// 74 blocks across 206 files recovered. 1,861 orphan blocks remain for other
/// reasons — the full invariant is worth stating, but it does not hold yet and
/// pretending otherwise would make this test lie.
/// </para>
/// </remarks>
[Fact]
public void EverySwitch_HasADefaultEdgeToARealBlock()
{
    string? path = RecoveredConstantTests.GameModulePathForTests();
    if (path is null) return;   // the author's own build; absent in a clean checkout

    HlModule module;
    using (var fs = File.OpenRead(path)) module = HlReader.Read(fs);

    var missing = new List<string>();
    foreach (HlFunction fn in module.Functions)
    {
        if (fn.Instructions.IsEmpty) continue;
        ControlFlowGraph cfg = GraphBuilder.Build(fn);

        foreach (BasicBlock block in cfg.Blocks)
        {
            if (block.Instructions[^1].Opcode != HlOpcode.Switch) continue;

            bool hasDefault = cfg.Successors(block.Id)
                .Any(e => e.Kind == EdgeKind.SwitchDefault
                          && e.ToBlock >= 0 && e.ToBlock < cfg.Blocks.Length);

            // A switch that ends the function has nothing to fall through to, and
            // that is the one case where no default edge is correct.
            if (block.End >= fn.Instructions.Length) continue;

            if (!hasDefault)
                missing.Add($"fn#{fn.FunctionIndex} block {block.Id} at offset {block.Start}");
        }
    }

    Assert.Empty(missing);
}

[Fact]
public void Build_TerminatorEdgeCountMatchesOpcodeShape()
    {
        var m = LoadFixture();
        foreach (var fn in m.Functions)
        {
            var cfg = GraphBuilder.Build(fn);
            foreach (var block in cfg.Blocks)
            {
                var last = block.Instructions[^1];
                int succCount = cfg.Successors(block.Id).Length;
                switch (last.Opcode)
                {
                    case HlOpcode.Ret:
                    case HlOpcode.Throw:
                    case HlOpcode.Rethrow:
                        Assert.Equal(0, succCount);
                        break;
                    case HlOpcode.JAlways:
                        Assert.Equal(1, succCount);
                        break;
                    case HlOpcode.JTrue:
                    case HlOpcode.JFalse:
                    case HlOpcode.JNull:
                    case HlOpcode.JNotNull:
                    case HlOpcode.JSLt:
                    case HlOpcode.JSGte:
                    case HlOpcode.JSGt:
                    case HlOpcode.JSLte:
                    case HlOpcode.JULt:
                    case HlOpcode.JUGte:
                    case HlOpcode.JNotLt:
                    case HlOpcode.JNotGte:
                    case HlOpcode.JEq:
                    case HlOpcode.JNotEq:
                        Assert.Equal(2, succCount);
                        break;
                }
            }
        }
    }

    [Fact]
    public void Build_EntryBlockContainsOffsetZero()
    {
        var m = LoadFixture();
        foreach (var fn in m.Functions)
        {
            if (fn.Instructions.IsEmpty) continue;
            var cfg = GraphBuilder.Build(fn);
            Assert.Equal(0, cfg.Block(cfg.EntryBlockId).Start);
        }
    }

    [Fact]
    public void Build_NeverThrowsForAnyFixtureFunction()
    {
        var m = LoadFixture();
        foreach (var fn in m.Functions)
            GraphBuilder.Build(fn);
    }
}
