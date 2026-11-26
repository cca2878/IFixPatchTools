namespace IFixPatch.Build.Tests;

public sealed class ExceptionHazardTests
{
    [Fact]
    public void RejectsNestedFinallyInsideAnotherFinallyHandlerWithSourceLocation()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int x = 1;
                  try { x += 1; }
                  finally {
                    try { x += 2; }
                    finally { x += 3; }
                  }
                  return x;
                }
              }
            }
            """);

        var (grafter, _) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        var diagnostic = Assert.Single(grafter.Diagnostics, d => d.Rule == "vm-nested-finally");
        Assert.Equal("fail", diagnostic.Severity);
        Assert.Contains("PatchImpl.cs:7:", diagnostic.Message);
    }

    [Fact]
    public void RejectsExceptionFiltersUnsupportedByTheVm()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  try { return 42; }
                  catch (System.Exception e) when (e != null) { return 0; }
                }
              }
            }
            """);

        var (grafter, _) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        var diagnostic = Assert.Single(grafter.Diagnostics, d => d.Rule == "vm-eh-kind");
        Assert.Equal("fail", diagnostic.Severity);
        Assert.Contains("Filter", diagnostic.Message);
    }

    [Fact]
    public void AllowsNestedFinallyInsideOuterTryAndAcrossSeparateHelperFrames()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int x = 0;
                  try {
                    try { x += 10; }
                    finally { x += 20; }
                  }
                  finally {
                    x += InnerCleanup();
                  }
                  return x;
                }
                private static int InnerCleanup() {
                  int y = 0;
                  try { y += 5; }
                  finally { y += 7; }
                  return y;
                }
              }
            }
            """);

        var (grafter, _) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.DoesNotContain(grafter.Diagnostics, d => d.Severity == "fail");
    }
}
