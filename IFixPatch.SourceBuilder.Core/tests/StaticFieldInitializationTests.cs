using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.SourceBuilder.Core.Tests;

public sealed class StaticFieldInitializationTests
{
    [Fact]
    public void EmitsDefaultsForNewStaticValueFieldsWithoutSourceInitializer()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public class State {
                public static int Count; public static long Long; public static bool Flag;
                public static float Float; public static double Double;
                public static System.DateTime Stamp; public static System.DayOfWeek Day;
                public static string Text; public const int Limit=64; public int Instance;
              }
              public static class Replacement { public static int Compute() { return ++State.Count; } }
            }
            """);
        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        using var assembly = AssemblyDefinition.ReadAssembly(output);
        var type = assembly.MainModule.Types.Single(type => type.Name.EndsWith("_Patch_State"));
        var cctor = Assert.Single(type.Methods, method => method.IsConstructor && method.IsStatic);
        var code = cctor.Body.Instructions;
        var initialized = new List<string>();
        for (var i = 0; i < code.Count - 1; i += 2)
        {
            Assert.Equal(OpCodes.Ldsflda, code[i].OpCode);
            Assert.Equal(OpCodes.Initobj, code[i + 1].OpCode);
            var field = Assert.IsAssignableFrom<FieldReference>(code[i].Operand);
            Assert.Equal(field.FieldType.FullName, Assert.IsAssignableFrom<TypeReference>(code[i + 1].Operand).FullName);
            initialized.Add(field.Name);
        }
        Assert.Equal(new[] { "Count", "Long", "Flag", "Float", "Double", "Stamp", "Day" }, initialized);
        Assert.Equal(OpCodes.Ret, code[^1].OpCode);
        Assert.Contains(grafter.Helpers, helper => helper.Grafted == cctor.FullName);
        var runtime = Assembly.Load(File.ReadAllBytes(output));
        var compute = runtime.GetType("Example.Calculator")!.GetMethod("Compute")!;
        Assert.Equal(1, compute.Invoke(null, null));
        Assert.Equal(2, compute.Invoke(null, null)); // initialization is once, not once per access
    }

    [Fact]
    public void InitializesBeforeExistingCctorReadsAndPreservesExplicitValues()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class State {
                public static int Observed=ReadLater(); public static int Later=42;
                public static bool Enabled=true; static int ReadLater() { return Later; }
              }
              public static class Replacement {
                public static int Compute() { return State.Enabled ? State.Observed+State.Later : -1; }
              }
            }
            """);
        var (_, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        using var assembly = AssemblyDefinition.ReadAssembly(output);
        var type = assembly.MainModule.Types.Single(type => type.Name.EndsWith("_Patch_State"));
        var code = type.Methods.Single(method => method.IsConstructor && method.IsStatic).Body.Instructions;
        Assert.Equal(3, code.Take(6).Count(instruction => instruction.OpCode == OpCodes.Initobj));
        Assert.Equal(OpCodes.Call, code[6].OpCode); // original ReadLater initializer follows all defaults
        Assert.Equal(42, Assembly.Load(File.ReadAllBytes(output)).GetType("Example.Calculator")!.GetMethod("Compute")!.Invoke(null, null));
    }

    [Fact]
    public void DoesNotInventCctorForReferenceOrInstanceFields()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public class State { public static string Text; public int Instance; public const int Limit=64; }
              public static class Replacement { public static int Compute() { return new State().Instance; } }
            }
            """);
        var (_, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        using var assembly = AssemblyDefinition.ReadAssembly(output);
        var type = assembly.MainModule.Types.Single(type => type.Name.EndsWith("_Patch_State"));
        Assert.DoesNotContain(type.Methods, method => method.IsConstructor && method.IsStatic);
    }

    [Fact]
    public void BoundNativeTypesKeepTheirInitializerOwnership()
    {
        using var fixture = new SyntheticTargetFixture();
        var manifest = CompilerPipelineTests.WriteSource(fixture, """
            namespace Patch {
              public static class Extension { public static int Extra; }
              public static class Replacement { public static int Compute() { return Extension.Extra; } }
            }
            """);
        manifest.TypeBindings.Add("Patch.Extension", "Example.Calculator");
        var (grafter, output) = CompilerPipelineTests.CompileAndGraft(fixture, CompiledGraftingTests.Prepare(fixture), manifest);
        using var assembly = AssemblyDefinition.ReadAssembly(output);
        var native = assembly.MainModule.GetType("Example.Calculator");
        Assert.Contains(grafter.AddedFields, field => field.EndsWith("Example.Calculator::Extra"));
        Assert.DoesNotContain(native.Methods, method => method.IsConstructor && method.IsStatic);
    }
}
