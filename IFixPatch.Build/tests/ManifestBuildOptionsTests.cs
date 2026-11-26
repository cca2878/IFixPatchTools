using System.Reflection;

namespace IFixPatch.Build.Tests;

public sealed class ManifestBuildOptionsTests
{
    [Fact]
    public void AppliesDefinesGeneratedConstantsAndCustomStackLimit()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static partial class Replacement {
                public static int Compute() {
            #if ENABLE_BONUS
                  return BuildTag.Length + 38;
            #else
                  return 0;
            #endif
                }
              }
            }
            """);
        manifest.Defines.Add("ENABLE_BONUS");
        manifest.GeneratedConstants["Patch.Replacement"] = new Dictionary<string, string> { ["BuildTag"] = "v123" };
        manifest.Limits.EvaluationStackLimit = 2048;

        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(42, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
        Assert.Equal(2048, grafter.Size.EvaluationStackLimit);
    }

    [Fact]
    public void WarningsAsErrorsFailsCompilationOnCompilerWarnings()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() { int unused = 1; return 42; }
              }
            }
            """);
        manifest.WarningsAsErrors = true;
        var prepared = CompiledGraftingTests.Prepare(fixture);

        var error = Assert.Throws<InvalidOperationException>(() =>
            new SourceCompiler().Compile(prepared, manifest, Path.Combine(fixture.DirectoryPath, "impl.dll")));
        Assert.Contains("CS0219", error.Message);
    }

    [Theory]
    [InlineData("1BAD")]
    [InlineData("A;B")]
    public void RejectsInvalidDefineSymbols(string badSymbol)
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, "namespace Patch { public static class Replacement { public static int Compute() => 42; } }");
        manifest.Defines.Add(badSymbol);
        var prepared = CompiledGraftingTests.Prepare(fixture);

        Assert.Throws<InvalidDataException>(() =>
            new SourceCompiler().Compile(prepared, manifest, Path.Combine(fixture.DirectoryPath, "impl.dll")));
    }
}
