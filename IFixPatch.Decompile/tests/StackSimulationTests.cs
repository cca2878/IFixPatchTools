using IFixPatch.Core;
using Mono.Cecil;

namespace IFixPatch.Decompile.Tests;

public sealed class StackSimulationTests
{
    [Fact]
    public void InfersTypesForOverflowConversionsArrayElementLoadsAndSizeof()
    {
        using var f = new DecompilerFixture();
        var p = f.Patch();
        // local 0: int64 from Conv_Ovf_I8; local 1: int32 from Sizeof; local 2: string from Ldelem_Ref on string[]
        var stringTypeId = p.ExternTypes.Count;
        p.ExternTypes.Add("System.String, mscorlib");
        var int32TypeId = 1;
        f.Method(p,
            f.Op("StackSpace", (3 << 16) | 4),
            f.Op("Ldarg", 0),
            f.Op("Conv_Ovf_I8"),
            f.Op("Stloc", 0),
            f.Op("Sizeof", int32TypeId),
            f.Op("Stloc", 1),
            f.Op("Ldc_I4", 1),
            f.Op("Newarr", stringTypeId),
            f.Op("Ldc_I4", 0),
            f.Op("Ldelem_Ref"),
            f.Op("Stloc", 2),
            f.Op("Ldloc", 1),
            f.Op("Ret", 1));
        f.Fix(p, 0, "Value", 1);

        var (report, _, _) = f.Decompile(p);
        Assert.Empty(report.Problems);
        Assert.Empty(report.Balance);

        using var ms = new MemoryStream(report.AssemblyImage);
        using var asm = AssemblyDefinition.ReadAssembly(ms);
        var method = asm.MainModule.Types.SelectMany(t => t.Methods).Single(m => m.Name == "Value__m0");
        Assert.Equal("System.Int64", method.Body.Variables[0].VariableType.FullName);
        Assert.Equal("System.Int32", method.Body.Variables[1].VariableType.FullName);
        Assert.Equal("System.String", method.Body.Variables[2].VariableType.FullName);
    }

    [Fact]
    public void InfersExactElementTypeForLdelemAny()
    {
        using var f = new DecompilerFixture();
        var p = f.Patch();
        var int32TypeId = 1;
        f.Method(p,
            f.Op("StackSpace", (1 << 16) | 4),
            f.Op("Ldc_I4", 2),
            f.Op("Newarr", int32TypeId),
            f.Op("Ldc_I4", 0),
            f.Op("Ldelem_Any", int32TypeId),
            f.Op("Stloc", 0),
            f.Op("Ldloc", 0),
            f.Op("Ret", 1));
        f.Fix(p, 0, "Value", 1);

        var (report, _, _) = f.Decompile(p);
        Assert.Empty(report.Problems);
        Assert.Empty(report.Balance);

        using var ms = new MemoryStream(report.AssemblyImage);
        using var asm = AssemblyDefinition.ReadAssembly(ms);
        var method = asm.MainModule.Types.SelectMany(t => t.Methods).Single(m => m.Name == "Value__m0");
        Assert.Equal("System.Int32", method.Body.Variables[0].VariableType.FullName);
    }

    [Fact]
    public void RethrowClearsStackAndRestoresBranchSnapshotAfterwards()
    {
        using var f = new DecompilerFixture();
        var p = f.Patch();
        f.Method(p,
            f.Op("StackSpace", (1 << 16) | 3),
            f.Op("Ldarg", 0),          // 1
            f.Op("Brfalse", 3),        // 2 -> 5
            f.Op("Ldc_I4", 10),        // 3
            f.Op("Ret", 1),            // 4
            f.Op("Ldc_I4", 20),        // 5
            f.Op("Stloc", 0),          // 6
            f.Op("Leave", 10),         // 7
            f.Op("Pop"),               // 8 (catch)
            f.Op("Rethrow"),           // 9
            f.Op("Ldloc", 0),          // 10
            f.Op("Ret", 1));           // 11
        p.Methods[0].Handlers.Add(new Eh { HandlerType = 0, CatchTypeId = -1, TryStart = 5, TryEnd = 8, HandlerStart = 8, HandlerEnd = 10 });
        f.Fix(p, 0, "Value", 1);

        var (report, owner, _) = f.Decompile(p);
        Assert.Empty(report.Problems);
        Assert.Empty(report.Balance);
        Assert.Equal(20, owner.GetMethod("Value__m0")!.Invoke(null, [0]));
    }
}
