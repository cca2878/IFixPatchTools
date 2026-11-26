namespace IFixPatch.Core.Tests;

public sealed class PatchDiffTests
{
    [Fact]
    public void ReportsNoDifferencesForEquivalentPatches()
    {
        var map = OpCodeMap.FromPairs([(10, "StackSpace"), (20, "Ldc_I4"), (30, "Ret")]);
        var left = SamplePatch(42);
        var right = SamplePatch(42);

        var diff = PatchDiff.Compare(left, map, right, map, 100, 100);
        Assert.False(diff.HasDifferences);
        Assert.Equal(0, diff.BytesDelta);
        Assert.Empty(diff.AddedFixes);
        Assert.Empty(diff.RemovedFixes);
        Assert.Empty(diff.ChangedFixes);
    }

    [Fact]
    public void ReportsAddedRemovedChangedFixesAndSideTableChanges()
    {
        var map = OpCodeMap.FromPairs([(10, "StackSpace"), (20, "Ldc_I4"), (30, "Ret")]);
        var left = SamplePatch(42);
        left.InternStrings.Add("old");

        var right = SamplePatch(99);
        right.Magic = 1234;
        right.InternStrings.Add("new");
        right.NewClasses.Add("Example.Added, Game");
        right.Methods.Add(new IFixMethod { Id = 1, Code = [new() { Code = 10, Operand = 1 }, new() { Code = 20, Operand = 7 }, new() { Code = 30, Operand = 1 }] });
        right.FixList.Add(new FixEntry { MethodId = 1, Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Extra" } });

        var diff = PatchDiff.Compare(left, map, right, map, 100, 140);
        Assert.True(diff.HasDifferences);
        Assert.True(diff.MagicChanged);
        Assert.Equal(40, diff.BytesDelta);
        Assert.Contains("Example.Counter::Extra()", diff.AddedFixes);
        Assert.Empty(diff.RemovedFixes);
        var changed = Assert.Single(diff.ChangedFixes);
        Assert.Equal("Example.Counter::Value()", changed.Signature);
        Assert.Equal(["old"], diff.RemovedStrings);
        Assert.Equal(["new"], diff.AddedStrings);
        Assert.Equal(["Example.Added, Game"], diff.AddedNewClasses);
    }

    private static PatchFile SamplePatch(int constant) => new()
    {
        FullyParsed = true,
        Magic = 42,
        ExternTypes = ["Example.Counter, Game"],
        Methods = [new() { Id = 0, Code = [new() { Code = 10, Operand = 1 }, new() { Code = 20, Operand = constant }, new() { Code = 30, Operand = 1 }] }],
        FixList = [new() { MethodId = 0, Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Value" } }],
    };
}
