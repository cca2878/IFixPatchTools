using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CecilFieldAttributes = Mono.Cecil.FieldAttributes;
using CecilTypeAttributes = Mono.Cecil.TypeAttributes;

namespace IFixPatch.Build.Tests;

public sealed class RvaArrayLoweringTests
{
    [Fact]
    public void LowersPrimitiveAndNegativeZeroConstantArraysWithoutPrivateImplementationDetails()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int[] ints = { 10, 0, 20, -5, 17 };
                  byte[] bytes = { 1, 2, 0, 4, 8 };
                  long[] longs = { 100L, 0L, -90L, 5L };
                  double[] doubles = { -0.0, 1.5, 2.5, 0.0 };
                  bool[] bools = { true, false, true, true };
                  char[] chars = { 'A', '\0', 'B', 'C' };
                  int negZero = System.BitConverter.DoubleToInt64Bits(doubles[0]) == unchecked((long)0x8000000000000000UL) ? 1 : 0;
                  int sum = ints[0] + ints[1] + ints[2] + ints[3] + ints[4]
                          + bytes[0] + bytes[1] + bytes[3] + bytes[4]
                          + (int)(longs[0] + longs[2] + longs[3])
                          + (int)(doubles[1] + doubles[2])
                          + (bools[0] && !bools[1] && bools[2] && bools[3] ? 1 : 0)
                          + (chars[0] == 'A' && chars[1] == '\0' && chars[3] == 'C' ? 1 : 0)
                          + negZero;
                  return sum; // 42 + 15 + 15 + 4 + 1 + 1 + 1 = 79
                }
              }
            }
            """);

        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.False(grafter.HasTypeGraph);
        Assert.Equal(79, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));

        using var grafted = AssemblyDefinition.ReadAssembly(output);
        Assert.DoesNotContain(grafted.MainModule.Types, t => t.Name.Contains("PrivateImplementationDetails"));
        var method = grafted.MainModule.GetType("Example.Calculator").Methods.Single(m => m.Name == "Compute");
        Assert.DoesNotContain(method.Body.Instructions, i => i.OpCode.Code == Code.Ldtoken && i.Operand is FieldReference);
        Assert.DoesNotContain(method.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "InitializeArray");
    }

    [Fact]
    public void LowersLargeConstantArrayInsideConditionalBranchWithoutShortBranchOverflow()
    {
        using var fixture = new SyntheticTargetFixture();
        var elements = string.Join(", ", Enumerable.Range(1, 80));
        var manifest = CompilerPipelineTests.WriteSource(fixture, $$"""
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  int flag = 1;
                  int total = 0;
                  if (flag > 0) {
                    int[] values = { {{elements}} };
                    for (int i = 0; i < values.Length; i++) total += values[i];
                  }
                  return total;
                }
              }
            }
            """);

        var (_, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(3240, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
    }

    [Fact]
    public void LowersConstantEnumArrayUsingUnderlyingPrimitiveType()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var kind = new TypeDefinition("Example", "Kind", CecilTypeAttributes.Public | CecilTypeAttributes.Sealed,
                new TypeReference("System", "Enum", module, module.TypeSystem.CoreLibrary));
            kind.Fields.Add(new FieldDefinition("value__", CecilFieldAttributes.Public | CecilFieldAttributes.SpecialName | CecilFieldAttributes.RTSpecialName, module.TypeSystem.Int32));
            kind.Fields.Add(new FieldDefinition("A", CecilFieldAttributes.Public | CecilFieldAttributes.Static | CecilFieldAttributes.Literal | CecilFieldAttributes.HasDefault, kind) { Constant = 10 });
            kind.Fields.Add(new FieldDefinition("B", CecilFieldAttributes.Public | CecilFieldAttributes.Static | CecilFieldAttributes.Literal | CecilFieldAttributes.HasDefault, kind) { Constant = 20 });
            kind.Fields.Add(new FieldDefinition("C", CecilFieldAttributes.Public | CecilFieldAttributes.Static | CecilFieldAttributes.Literal | CecilFieldAttributes.HasDefault, kind) { Constant = 12 });
            module.Types.Add(kind);
        });
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Replacement {
                public static int Compute() {
                  Example.Kind[] kinds = { Example.Kind.A, Example.Kind.B, Example.Kind.C };
                  return (int)kinds[0] + (int)kinds[1] + (int)kinds[2];
                }
              }
            }
            """);

        var (_, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        Assert.Equal(42, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
    }
}
