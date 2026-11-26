using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build.Tests;

public sealed class InstanceFieldDefaultsTests
{
    [Fact]
    public void MaterializesExplicitZeroStoresForNonInt32PrimitiveInstanceFieldsWhilePreservingExplicitInitializers()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public class Metrics {
                public long Bytes;
                public ulong UnsignedBytes;
                public float Elapsed;
                public double Rate;
                public System.IntPtr Handle;
                public long Explicit = 42L;
                public int PlainInt;
                public string Label;
                public Metrics() {}
                public Metrics(int unused) : this() { PlainInt = unused; }
              }
              public static class Replacement {
                public static int Compute() {
                  var m = new Metrics(0);
                  return m.Bytes == 0L && m.UnsignedBytes == 0UL && m.Elapsed == 0f && m.Rate == 0d && m.Handle == System.IntPtr.Zero && m.PlainInt == 0
                      ? (int)m.Explicit : -1;
                }
              }
            }
            """);

        var (_, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(42, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));

        using var grafted = AssemblyDefinition.ReadAssembly(output);
        var metricsType = grafted.MainModule.Types.Single(t => t.Name.EndsWith("Patch_Metrics", StringComparison.Ordinal));
        var defaultCtor = metricsType.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
        var chainingCtor = metricsType.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1);

        var storedInDefault = defaultCtor.Body.Instructions
            .Where(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name)
            .ToList();
        Assert.Contains("Bytes", storedInDefault);
        Assert.Contains("UnsignedBytes", storedInDefault);
        Assert.Contains("Elapsed", storedInDefault);
        Assert.Contains("Rate", storedInDefault);
        Assert.Contains("Handle", storedInDefault);
        Assert.Contains("Explicit", storedInDefault);
        Assert.DoesNotContain("PlainInt", storedInDefault);
        Assert.DoesNotContain("Label", storedInDefault);

        // Chaining constructor delegates to this(), so it must not duplicate field zero stores.
        var storedInChaining = chainingCtor.Body.Instructions
            .Where(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name)
            .ToList();
        Assert.DoesNotContain("Bytes", storedInChaining);
        Assert.Contains("PlainInt", storedInChaining);
    }
}
