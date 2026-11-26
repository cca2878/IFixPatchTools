using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build.Tests;

public sealed class BaseProxyAndDiagnosticsTests
{
    [Theory]
    [InlineData("__iFixBaseProxy_")]
    [InlineData("<>iFixBaseProxy_")]
    public void RebindsNativeBaseProxyCallsToExactNativeProxyNameWithoutRegisteringInProcessConfig(string nativePrefix)
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var owner = module.GetType("Example.Calculator");
            SyntheticTargetFixture.Method(owner, "Calculate", false, module.TypeSystem.Int32, module.TypeSystem.Int32);
            SyntheticTargetFixture.Method(owner, nativePrefix + "Calculate", false, module.TypeSystem.Int32, module.TypeSystem.Int32);
        });
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  Example.Calculator calc = null;
                  return calc == null ? 42 : calc.__iFixBaseProxy_Calculate(7);
                }
              }
            }
            """);

        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Empty(grafter.Helpers);
        using var grafted = AssemblyDefinition.ReadAssembly(output);
        var compute = grafted.MainModule.GetType("Example.Calculator").Methods.Single(m => m.Name == "Compute");
        var proxyCall = compute.Body.Instructions
            .Select(i => i.Operand)
            .OfType<MethodReference>()
            .Single(m => m.Name.Contains("iFixBaseProxy_Calculate"));
        Assert.Equal(nativePrefix + "Calculate", proxyCall.Name);
    }

    [Fact]
    public void RejectsDuplicateTargetsAndExpectedSlotMismatch()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, "namespace Patch { public static class Replacement { public static int Compute() => 42; } }");
        var prepared = CompiledGraftingTests.Prepare(fixture);

        manifest.Patches[0].ExpectedSlot = 999;
        var slotError = Assert.Throws<InvalidDataException>(() => CompilerPipelineTests.CompileAndGraft(fixture, prepared, manifest));
        Assert.Contains("expected 999, resolved 3", slotError.Message);

        manifest.Patches[0].ExpectedSlot = 3;
        manifest.Patches.Add(new PatchBinding { Target = manifest.Patches[0].Target, Implementation = manifest.Patches[0].Implementation });
        var dupError = Assert.Throws<InvalidDataException>(() => CompilerPipelineTests.CompileAndGraft(fixture, prepared, manifest));
        Assert.Contains("Duplicate patch binding target", dupError.Message);
    }

    [Fact]
    public void ExcludesMatchedPatternsInExcludeSources()
    {
        using var fixture = new SyntheticTargetFixture();
        var srcDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "src")).FullName;
        File.WriteAllText(Path.Combine(srcDir, "Main.cs"), "namespace Patch { public static partial class Replacement { public static int Compute() => 42; } }");
        File.WriteAllText(Path.Combine(srcDir, "Excluded.cs"), "namespace Patch { public static partial class Replacement { this is invalid c# } }");
        var manifestPath = Path.Combine(fixture.DirectoryPath, "patch.json");
        SourceBuilderJson.Save(manifestPath, new PatchManifest
        {
            AssemblyName = "ExcludeTest",
            Sources = ["src/*.cs"],
            ExcludeSources = ["src/Excluded.cs", "src/NonExistent*.cs"],
            Patches = [new() { Target = "System.Int32 Example.Calculator::Compute()", Implementation = "System.Int32 Patch.Replacement::Compute()" }],
        });

        var resolved = PathAndHash.LoadResolvedManifest(manifestPath);
        Assert.Equal([Path.Combine(srcDir, "Main.cs")], resolved.Sources);
    }

    [Fact]
    public void EmitsReturnTypeAmbiguityWarningDuringBuild()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var holder = SyntheticTargetFixture.Class(module, "Example", "Converter");
            var toInt = SyntheticTargetFixture.Method(holder, "op_Explicit", true, module.TypeSystem.Int32, holder);
            toInt.IsSpecialName = true;
            toInt.IsHideBySig = true;
            var toString = SyntheticTargetFixture.Method(holder, "op_Explicit", true, module.TypeSystem.String, holder);
            toString.IsSpecialName = true;
            toString.IsHideBySig = true;
        });
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  Example.Converter c = null;
                  return c == null ? 42 : (int)c;
                }
              }
            }
            """);

        var (grafter, _) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        var warning = Assert.Single(grafter.Diagnostics, d => d.Rule == "return-type-ambiguity");
        Assert.Equal("warn", warning.Severity);
        Assert.Contains("PatchImpl.cs:", warning.Message);
        Assert.Contains("op_Explicit", warning.Message);
    }

    [Fact]
    public void SuggestsClosestAvailableDynamicWrappersWhenDelegateSignatureIsNotCovered()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var wrapper = module.GetType("IFix.ILFixDynamicMethodWrapper");
            SyntheticTargetFixture.Method(wrapper, "__Gen_Wrap_0", false, module.TypeSystem.Void, module.TypeSystem.Object, module.TypeSystem.Object);
        });
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int captured = 1;
                  System.Action<string, System.Exception> log = (s, e) => { captured++; };
                  log("a", null);
                  return captured + 40;
                }
              }
            }
            """);

        var error = Assert.Throws<NotSupportedException>(() => CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest));
        Assert.Contains("delegate wrapper does not cover", error.Message);
        Assert.Contains("Closest available wrappers", error.Message);
        Assert.Contains("System.Void (System.Object, System.Object)", error.Message);
    }
}
