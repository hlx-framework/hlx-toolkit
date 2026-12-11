using System.Collections.Immutable;
using System.IO;
using HLX.Analysis;
using HLX.Core;
using HLX.Core.IO;

namespace HLX.Analysis.Tests;

/// <summary>
/// Checks every recovered numeric constant against the pool entry the bytecode
/// names.
/// </summary>
/// <remarks>
/// <para>
/// This is the oracle for a class of bug that no hand-built fixture can catch.
/// An <c>Int</c> op's operand is an index into the module's integer pool, not the
/// number - and reading it as the number produces values that are wrong by
/// whatever their pool position happened to be. A fixture cannot see it: the
/// operand is a small plausible integer either way. It also produced the quiet
/// failure mode where the values came back <em>missing</em> rather than wrong,
/// which reads as "nothing to recover" instead of "the recovery is broken".
/// </para>
/// <para>
/// So the check runs against a real module and re-derives the expected number
/// from the pool independently of the evaluator. Where a site was not recovered
/// the test says nothing; where one was, it has to be right.
/// </para>
/// <para>
/// Skipped when the game module is absent - these are the author's own build, not
/// a redistributable fixture, and the suite has to pass without it.
/// </para>
/// </remarks>
public class RecoveredConstantTests
{
    /// <summary>
    /// The game module, or null when it is not present.
    /// </summary>
    /// <remarks>
    /// Shared by the tests that can only say something against a real module: a
    /// hand-built fixture is too small to contain the shapes that matter.
    /// </remarks>
    internal static string? GameModulePathForTests() => GameModulePath();

    private static string? GameModulePath()
    {
        // tests/HLX.Analysis.Tests/bin/<cfg>/<tfm>/ -> walk up to the repo, then
        // out to the sibling project that holds the module.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HLX.slnx")))
            dir = dir.Parent;

        var path = dir is null
            ? null
            : Path.GetFullPath(Path.Combine(
                dir.FullName, "..", "farever-build", "hlboot.dat"));

        return path is not null && File.Exists(path) ? path : null;
    }

    [Fact]
    public void EveryRecoveredNumericConstant_MatchesThePoolItNames()
    {
        string? path = GameModulePath();
        if (path is null) return;   // author's own build; absent in a clean checkout

        HlModule module;
        using (var fs = File.OpenRead(path!)) module = HlReader.Read(fs);

        var init = GlobalInitialisers.Build(module);
        var fn = module.Functions.First(f => f.FunctionIndex == module.EntryPoint);

        var checkedCount = 0;
        var failures = new List<string>();

        for (int k = 2; k < fn.Instructions.Length; k++)
        {
            HlInstruction store = fn.Instructions[k];
            if (store.Opcode != HlOpcode.SetField || store.Operands.Length < 3) continue;

            // The companion is named by the global that loads it, not by the
            // register's declared type - matching hlx-boot's staticfields.c.
            HlInstruction load = fn.Instructions[k - 1];
            if (load.Opcode != HlOpcode.GetGlobal || load.Operands.Length < 2) continue;
            if (load.Operands[0] != store.Operands[0]) continue;
            if ((uint)load.Operands[1] >= (uint)module.Globals.Length) continue;
            if ((uint)module.Globals[load.Operands[1]] >= (uint)module.Types.Length) continue;
            if (module.Types[module.Globals[load.Operands[1]]] is not ObjectType companion)
                continue;

            HlInstruction lit = fn.Instructions[k - 2];
            if (lit.Operands.Length < 2 || lit.Operands[0] != store.Operands[2]) continue;

            string? expected = lit.Opcode switch
            {
                HlOpcode.Int when (uint)lit.Operands[1] < (uint)module.Ints.Length =>
                    ((int)module.Ints[lit.Operands[1]]).ToString(),
                HlOpcode.Float when (uint)lit.Operands[1] < (uint)module.Floats.Length =>
                    module.Floats[lit.Operands[1]].ToString("R"),
                _ => null,
            };
            if (expected is null) continue;

            string? got = init.StaticAt(companion.Name, store.Operands[1])?.Text;
            if (got is null) continue;   // not recovered - nothing to check

            checkedCount++;
            if (got != expected)
                failures.Add($"{companion.Name} slot {store.Operands[1]}: "
                    + $"recovered {got}, pool says {expected}");
        }

        Assert.True(checkedCount > 0,
            "no recovered constant matched the pool-literal pattern; the "
            + "recovery path this asserts on no longer runs");

        Assert.Empty(failures);
    }
}