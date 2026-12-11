using System.Collections.Immutable;
using HLX.Core;

namespace HLX.Analysis.Tests;

/// <summary>
/// Global-slot naming. HashLink v4+ stores only type indices for globals, so names
/// come from the reverse link - the type that owns the slot - with a synthesized
/// fallback for everything else.
/// </summary>
public class GlobalNamesTests
{
    // The globals table is sized to cover every slot the types link to, since a
// slot outside it is not addressable.
    private static HlModule Module(params HlType[] types)
    {
        int highest = 0;
        foreach (HlType t in types)
        {
            int slot = t switch
            {
                ObjectType o => o.GlobalValue,
                EnumType e => e.GlobalValue,
                _ => 0,
            };
            if (slot > highest) highest = slot;
        }

        var globals = ImmutableArray.CreateBuilder<int>(Math.Max(8, highest + 1));
        globals.AddRange(Enumerable.Repeat(0, globals.Capacity));

        return new HlModule(
            new HlHeader(4, HlFeatureFlags.None),
            [], [], [], [], [.. types], [], [], globals.ToImmutable(), [], 0, []);
    }

    private static ObjectType Class(string name, int global) =>
        new(name, null, global, [], [], []);

    [Fact]
    public void ClassLinkedToASlot_AdoptsItsShortName()
    {
        var m = Module(Class("pkg.Date", 3));
        var names = GlobalNames.Build(m);

        Assert.Equal("Date", names.NameOf(3));
        Assert.True(names.IsTypeLinked(3));
    }

    [Fact]
    public void EnumLinkedToASlot_IsNamedToo()
    {
        var m = Module(new EnumType("game.State", 2, []));
        var names = GlobalNames.Build(m);

        Assert.Equal("State", names.NameOf(2));
        Assert.True(names.IsTypeLinked(2));
    }

    [Fact]
    public void UnlinkedSlot_GetsASyntheticName()
    {
        var m = Module(Class("pkg.Date", 0));
        var names = GlobalNames.Build(m);

        Assert.Equal("g1", names.NameOf(1));
        Assert.False(names.IsTypeLinked(1));
    }

    [Fact]
    public void GlobalValueOfZero_MeansNoSlotAndIsIgnored()
    {
        var m = Module(Class("pkg.Date", 0));
        var names = GlobalNames.Build(m);

        Assert.Equal("g0", names.NameOf(0));
        Assert.False(names.IsTypeLinked(0));
    }

    [Fact]
    public void TypesSharingASlot_ResolveToTheBaseType()
    {
        // Haxe folds an abstract's implementations into one union slot.
        var m = Module(
            Class("hl.types.ArrayObj", 6),
            Class("hl.types.ArrayBase", 6),
            Class("hl.types.ArrayDyn", 6));

        Assert.Equal("ArrayBase", GlobalNames.Build(m).NameOf(6));
    }

    [Fact]
    public void NameCollidingWithASyntheticSlot_IsDisambiguated()
    {
        // A class literally called g1 would collide with the synthesized name for
        // slot 1; generated source has to be able to declare both.
        var m = Module(Class("g1", 5));
        var names = GlobalNames.Build(m);

        Assert.Equal("g1", names.NameOf(5));   // the real class keeps the slot it owns
        Assert.Equal("g1_2", names.NameOf(1)); // the synthetic one is suffixed
    }

    [Fact]
    public void KeywordOrUnusableTypeName_FallsBackToSynthetic()
    {
        var m = Module(new EnumType("new", 1, []));
        var names = GlobalNames.Build(m);

        Assert.Equal("g1", names.NameOf(1));
        Assert.False(names.IsTypeLinked(1));
    }

    [Fact]
    public void OutOfRangeSlot_DoesNotThrow()
    {
        var names = GlobalNames.Build(Module(Class("pkg.Date", 0)));

        Assert.Equal("g99", names.NameOf(99));
    }

    [Fact]
    public void NoGlobals_YieldsNoNames()
    {
        Assert.Equal("g4", GlobalNames.Build(Module()).NameOf(4));
    }

    [Fact]
    public void EverySlotGetsADistinctName()
    {
        var m = Module(
            Class("pkg.A", 0), Class("pkg.B", 1), Class("pkg.A", 2),   // duplicate name
            new EnumType("pkg.A", 3, []));                               // same name, different kind
        var names = GlobalNames.Build(m);

        var all = Enumerable.Range(0, 6).Select(names.NameOf).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
    }
}