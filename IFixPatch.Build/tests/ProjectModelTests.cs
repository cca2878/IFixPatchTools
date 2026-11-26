using Mono.Cecil;

namespace IFixPatch.Build.Tests;

public sealed class ProjectModelTests
{
    [Fact]
    public void CsprojWithPatchTargetAttributeBuildsGraftsAndStripsAnnotationsReference()
    {
        using var fixture = new SyntheticTargetFixture();
        var prepared = fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");
        Assert.NotNull(prepared.TargetPropsPath);
        Assert.True(File.Exists(prepared.TargetPropsPath));

        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "MyPatch")).FullName;
        var csproj = Path.Combine(projDir, "MyPatch.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        var implCs = Path.Combine(projDir, "PatchImpl.cs");
        File.WriteAllText(implCs, """
            using IFixPatch.Annotations;

            namespace MyPatch;

            public static class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), ExpectedSlot = 3)]
                public static int ComputeHook() => 777;
            }
            """);

        var buildOut = Path.Combine(fixture.DirectoryPath, "build-out");
        var report = new BuildPipeline().Build(preparedProfilePath, csproj, buildOut);

        var binding = Assert.Single(report.Bindings);
        Assert.Equal("System.Int32 Example.Calculator::Compute()", binding.Target);
        Assert.Equal(3, binding.NativeSlot);
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(csproj));
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(implCs));
        Assert.DoesNotContain(report.Diagnostics, d => d.Severity == "fail");

        using var grafted = AssemblyDefinition.ReadAssembly(report.GraftedAssembly, new ReaderParameters { InMemory = true });
        Assert.DoesNotContain(grafted.MainModule.AssemblyReferences, r => r.Name == TargetPropsWriter.AnnotationsAssemblyName);
        Assert.DoesNotContain(grafted.MainModule.AssemblyReferences, r => r.Name == "MyPatch");
    }

    [Fact]
    public void CsprojWithProjectReferenceComponentAndGenericHelperGraftsMultiAssembly()
    {
        using var fixture = new SyntheticTargetFixture();
        var prepared = fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var coreDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "SharedCore")).FullName;
        var coreProj = Path.Combine(coreDir, "SharedCore.csproj");
        File.WriteAllText(coreProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        var coreCs = Path.Combine(coreDir, "CoreHelpers.cs");
        File.WriteAllText(coreCs, """
            namespace SharedCore;

            public class Counter
            {
                public int Value;
                public Counter(int start) { Value = start; }
                public int Add(int delta) => Value + delta;
            }

            public static class CoreHelpers
            {
                public static T Identity<T>(T value) => value;
                public static int MakeSum(int a, int b) => new Counter(Identity(a)).Add(b);
            }
            """);

        var patchDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "FeaturePatch")).FullName;
        var patchProj = Path.Combine(patchDir, "FeaturePatch.csproj");
        File.WriteAllText(patchProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <ItemGroup>
                <ProjectReference Include="../SharedCore/SharedCore.csproj" />
              </ItemGroup>
            </Project>
            """);
        var patchCs = Path.Combine(patchDir, "Hooks.cs");
        File.WriteAllText(patchCs, """
            using IFixPatch.Annotations;
            using SharedCore;

            namespace FeaturePatch;

            public static class Hooks
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int ComputeHook() => CoreHelpers.MakeSum(40, 2);
            }
            """);

        var buildOut = Path.Combine(fixture.DirectoryPath, "multi-out");
        var report = new BuildPipeline().Build(preparedProfilePath, patchProj, buildOut);

        Assert.Single(report.Bindings);
        Assert.NotNull(report.CompanionAssemblies);
        Assert.Contains(report.CompanionAssemblies!, p => Path.GetFileName(p) == "SharedCore.dll");
        Assert.True(report.HasTypeGraph);
        Assert.Contains(report.NewTypes, t => t.Contains("SharedCore_SharedCore_Counter", StringComparison.Ordinal));
        Assert.Contains(report.Helpers, h => h.Implementation.Contains("MakeSum", StringComparison.Ordinal));
        Assert.Contains(report.Helpers, h => h.Implementation.Contains("Identity__mono_", StringComparison.Ordinal));
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(coreProj));
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(coreCs));
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(patchCs));

        using var grafted = AssemblyDefinition.ReadAssembly(report.GraftedAssembly, new ReaderParameters { InMemory = true });
        Assert.DoesNotContain(grafted.MainModule.AssemblyReferences, r => r.Name == "SharedCore");
        Assert.DoesNotContain(grafted.MainModule.AssemblyReferences, r => r.Name == "FeaturePatch");
        Assert.DoesNotContain(grafted.MainModule.AssemblyReferences, r => r.Name == TargetPropsWriter.AnnotationsAssemblyName);
    }

    [Fact]
    public void CompositeCsprojSupportsOverrideAndExcludeOfReferencedPatchTargets()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var calc = module.GetType("Example.Calculator");
            SyntheticTargetFixture.Method(calc, "Method1", isStatic: true, module.TypeSystem.Int32);
        });
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var subDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "SubPatch")).FullName;
        var subProj = Path.Combine(subDir, "SubPatch.csproj");
        File.WriteAllText(subProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        File.WriteAllText(Path.Combine(subDir, "SubHooks.cs"), """
            using IFixPatch.Annotations;

            namespace SubPatch;

            public static class SubHooks
            {
                public static int SubLogic() => 10;

                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int HookCompute() => SubLogic();

                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Method1))]
                public static int HookMethod1() => 20;
            }
            """);

        var allDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "AllInOne")).FullName;
        var allProj = Path.Combine(allDir, "AllInOne.csproj");
        File.WriteAllText(allProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <ItemGroup>
                <ProjectReference Include="../SubPatch/SubPatch.csproj" />
              </ItemGroup>
            </Project>
            """);
        var allCs = Path.Combine(allDir, "Dispatcher.cs");
        File.WriteAllText(allCs, """
            using IFixPatch.Annotations;
            using SubPatch;

            [assembly: PatchExclude(typeof(Example.Calculator), nameof(Example.Calculator.Method1))]

            namespace AllInOne;

            public static class Dispatcher
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), Override = true)]
                public static int DispatchCompute() => SubHooks.SubLogic() + 1;
            }
            """);

        var report = new BuildPipeline().Build(preparedProfilePath, allProj, Path.Combine(fixture.DirectoryPath, "all-out"));
        var binding = Assert.Single(report.Bindings);
        Assert.Equal("System.Int32 Example.Calculator::Compute()", binding.Target);
        Assert.Equal("System.Int32 AllInOne.Dispatcher::DispatchCompute()", binding.Implementation);

        // Removing Override = true causes a clear duplicate target failure.
        File.WriteAllText(allCs, """
            using IFixPatch.Annotations;

            [assembly: PatchExclude(typeof(Example.Calculator), nameof(Example.Calculator.Method1))]

            namespace AllInOne;

            public static class Dispatcher
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int DispatchCompute() => 99;
            }
            """);
        var ex = Assert.Throws<InvalidDataException>(() =>
            new BuildPipeline().Build(preparedProfilePath, allProj, Path.Combine(fixture.DirectoryPath, "all-fail")));
        Assert.Contains("Duplicate [PatchTarget]", ex.Message);
    }

    [Fact]
    public void PatchTargetDisambiguatesOverloadsByAbiAndPatchExtensionBindsTargetType()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var calc = module.GetType("Example.Calculator");
            var overloaded = SyntheticTargetFixture.Method(calc, "Compute", isStatic: true, module.TypeSystem.Int32, module.TypeSystem.Int32);
            var idTagAttr = new TypeDefinition("IFix.Core", "IDTagAttribute", TypeAttributes.Public,
                new TypeReference("System", "Attribute", module, module.TypeSystem.CoreLibrary));
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            idTagAttr.Methods.Add(ctor);
            module.Types.Add(idTagAttr);
            var attr = new CustomAttribute(ctor);
            attr.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.Int32, 1));
            overloaded.CustomAttributes.Add(attr);

            var idmap0 = module.GetType("IFix.IDMAP0");
            idmap0.Fields.Add(new FieldDefinition("Example-Calculator-Compute1",
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault, idmap0)
            { Constant = 4 });
        });
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "OverloadPatch")).FullName;
        var csproj = Path.Combine(projDir, "OverloadPatch.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        File.WriteAllText(Path.Combine(projDir, "Impl.cs"), """
            using IFixPatch.Annotations;

            namespace OverloadPatch;

            [PatchExtension(typeof(Example.Calculator))]
            public class CalculatorExt
            {
                public int Extra = 5;
            }

            public static class Impl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), ExpectedSlot = 3)]
                public static int HookZero() => 1;

                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), ExpectedSlot = 4)]
                public static int HookOne(int x) => x + 1;
            }
            """);

        var report = new BuildPipeline().Build(preparedProfilePath, csproj, Path.Combine(fixture.DirectoryPath, "overload-out"));
        Assert.Equal(2, report.Bindings.Count);
        Assert.Contains(report.Bindings, b => b.Target == "System.Int32 Example.Calculator::Compute()" && b.NativeSlot == 3);
        Assert.Contains(report.Bindings, b => b.Target == "System.Int32 Example.Calculator::Compute(System.Int32)" && b.NativeSlot == 4);
        Assert.Contains(report.AddedFields, f => f.Contains("Example.Calculator::Extra", StringComparison.Ordinal));
    }
}
