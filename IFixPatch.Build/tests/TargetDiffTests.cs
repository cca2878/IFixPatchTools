using Mono.Cecil;

namespace IFixPatch.Build.Tests;

public sealed class TargetDiffTests
{
    [Fact]
    public void DetectsSlotDriftFieldChangesBridgeAndWrapperDeltaAndManifestImpact()
    {
        using var leftFixture = new SyntheticTargetFixture();
        using var rightFixture = new SyntheticTargetFixture();

        // Mutate right target: shift Compute slot 3 -> 17, change Offset field type to Int64, add bridge & wrapper, remove nothing
        rightFixture.Change(module =>
        {
            var map = module.GetType("IFix.IDMAP0");
            map.Fields.Single(f => f.Name == "Example-Calculator-Compute0").Constant = 17;
            var calc = module.GetType("Example.Calculator");
            calc.Fields.Single(f => f.Name == "Offset").FieldType = module.TypeSystem.Int64;
            SyntheticTargetFixture.Method(calc, "AddedMethod", true, module.TypeSystem.Void);
            var bridge = module.GetType("IFix.ILFixInterfaceBridge");
            bridge.Interfaces.Add(new InterfaceImplementation(new TypeReference("System", "IDisposable", module, module.TypeSystem.CoreLibrary)));
            var wrapper = module.GetType("IFix.ILFixDynamicMethodWrapper");
            SyntheticTargetFixture.Method(wrapper, "__Gen_Wrap_0", false, module.TypeSystem.Void, module.TypeSystem.Object);
        });

        var leftPrepared = leftFixture.Prepare();
        var rightPrepared = rightFixture.Prepare();
        var manifest = new PatchManifest
        {
            Patches =
            [
                new() { Target = "System.Int32 Example.Calculator::Compute()", Implementation = "System.Int32 P::Compute()", ExpectedSlot = 3 },
                new() { Target = "System.Void Example.Calculator::Removed()", Implementation = "System.Void P::Removed()" },
            ],
        };

        var diff = TargetDiff.Compare(leftPrepared, rightPrepared, manifest);
        Assert.Contains("System.Void Example.Calculator::AddedMethod()", diff.AddedMethods);
        Assert.Single(diff.SlotChanges, s => s.Signature == "System.Int32 Example.Calculator::Compute()" && s.LeftSlot == 3 && s.RightSlot == 17);
        Assert.Single(diff.ChangedFields, f => f.Name == "Offset" && f.LeftFieldType == "System.Int32" && f.RightFieldType == "System.Int64");
        Assert.Contains("System.IDisposable", diff.AddedBridges);
        Assert.Contains("System.Void (System.Object)", diff.AddedWrappers);
        Assert.True(diff.HasManifestBreakages);
        Assert.Equal("ExpectedSlotMismatch", diff.ManifestImpacts![0].Status);
        Assert.Equal("MissingInRight", diff.ManifestImpacts[1].Status);
    }
}
