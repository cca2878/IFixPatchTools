using System.Reflection;

namespace IFixPatch.Build.Tests;

public sealed class GenericHelperMonomorphizerTests
{
    [Fact]
    public void MonomorphizesNestedGenericHelpersCollectionsAndValueDefaults()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            using System.Collections.Generic;
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  var list = new List<int> { 10, 20, 12 };
                  var copy = CopyList<int>(list);
                  var map = new Dictionary<string, int> { ["a"] = 5 };
                  int v = GetOrDefault<string, int>(map, "a") + GetOrDefault<string, int>(map, "missing");
                  return SumNested<int>(copy) + v - 5;
                }

                static List<T> CopyList<T>(List<T> source) {
                  var dst = new List<T>(source.Count);
                  for (int i = 0; i < source.Count; i++) dst.Add(source[i]);
                  return dst;
                }

                static TVal GetOrDefault<TKey, TVal>(Dictionary<TKey, TVal> map, TKey key) {
                  return map.TryGetValue(key, out TVal value) ? value : default(TVal);
                }

                static int SumNested<T>(List<T> items) {
                  return CountOf<T>(items) == 3 ? 42 : 0;
                }

                static int CountOf<U>(List<U> items) => items.Count;
              }
            }
            """);

        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(4, grafter.Helpers.Count);
        var loaded = Assembly.Load(File.ReadAllBytes(output));
        Assert.Equal(42, loaded.GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
    }

    [Fact]
    public void MonomorphizesMultipleClosedInstantiationsOfTheSameHelperWithoutColliding()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int a = Wrap<int>(40);
                  string b = Wrap<string>("ok");
                  return a + b.Length;
                }
                static T Wrap<T>(T value) => value;
              }
            }
            """);

        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(2, grafter.Helpers.Count);
        var loaded = Assembly.Load(File.ReadAllBytes(output));
        Assert.Equal(42, loaded.GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
    }

    [Fact]
    public void RejectsUnboundedRecursiveGenericInstantiations()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            using System.Collections.Generic;
            namespace Patch {
              public static class Replacement {
                public static int Compute() => Recurse<int>(0);
                static int Recurse<T>(int depth) => depth > 0 ? 42 : Recurse<List<T>>(depth + 1);
              }
            }
            """);

        var error = Assert.Throws<NotSupportedException>(() => CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest));
        Assert.Contains("Unbounded recursive generic helper instantiation", error.Message);
    }
}
