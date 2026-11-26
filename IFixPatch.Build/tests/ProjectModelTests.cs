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

    [Fact]
    public async Task CsprojRecordsConstOnlyFilesInBuildReportSourcesAndDetectsPostBuildEdits()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "ConstTrackPatch")).FullName;
        var csproj = Path.Combine(projDir, "ConstTrackPatch.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        var constOnlyCs = Path.Combine(projDir, "PatchConfig.cs");
        File.WriteAllText(constOnlyCs, """
            namespace ConstTrackPatch;

            internal static class PatchConfig
            {
                internal const int MagicAnswer = 42;
            }
            """);
        File.WriteAllText(Path.Combine(projDir, "PatchImpl.cs"), """
            using IFixPatch.Annotations;

            namespace ConstTrackPatch;

            public static class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int HookCompute() => PatchConfig.MagicAnswer;
            }
            """);

        var buildOut = Path.Combine(fixture.DirectoryPath, "const-out");
        var report = new BuildPipeline().Build(preparedProfilePath, csproj, buildOut);
        Assert.Contains(report.Sources, s => Path.GetFullPath(s.Path) == Path.GetFullPath(constOnlyCs));

        // Mutating the const-only file after compile must be caught by PatchGenerator's source drift check.
        File.WriteAllText(constOnlyCs, """
            namespace ConstTrackPatch;

            internal static class PatchConfig
            {
                internal const int MagicAnswer = 99;
            }
            """);
        var reportPath = Path.Combine(buildOut, "build-report.json");
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PatchGenerator.GenerateAsync(preparedProfilePath, reportPath, Path.Combine(fixture.DirectoryPath, "out.bytes")));
        Assert.Contains("PatchConfig.cs", ex.Message);
    }

    [Fact]
    public void SingleAssemblyCompositeSupportsOverrideExcludeAndZeroForwardingPatchBind()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var calc = module.GetType("Example.Calculator");
            SyntheticTargetFixture.Method(calc, "Method1", isStatic: true, module.TypeSystem.Int32);
            SyntheticTargetFixture.Method(calc, "Method2", isStatic: true, module.TypeSystem.Int32);
        });
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "SingleAio")).FullName;
        var csproj = Path.Combine(projDir, "SingleAio.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
            </Project>
            """);
        File.WriteAllText(Path.Combine(projDir, "AdapterA.cs"), """
            using IFixPatch.Annotations;

            namespace AdapterA;

            public static class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int HookCompute() => 10;

                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Method1))]
                public static int HookMethod1() => 11;

                // No [PatchTarget] here; bound directly via [assembly: PatchBind] with zero forwarding layer.
                public static int HandleMethod2() => 22;
            }
            """);
        File.WriteAllText(Path.Combine(projDir, "AdapterB.cs"), """
            using IFixPatch.Annotations;

            namespace AdapterB;

            public static class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int HookCompute() => 20;
            }
            """);
        File.WriteAllText(Path.Combine(projDir, "AllInOne.cs"), """
            using IFixPatch.Annotations;

            [assembly: PatchExclude(typeof(Example.Calculator), nameof(Example.Calculator.Method1))]
            [assembly: PatchBind(typeof(Example.Calculator), nameof(Example.Calculator.Method2),
                                 typeof(AdapterA.PatchImpl), nameof(AdapterA.PatchImpl.HandleMethod2))]

            namespace AllInOne;

            public static class Dispatcher
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), Override = true)]
                public static int DispatchCompute() => AdapterA.PatchImpl.HookCompute() + AdapterB.PatchImpl.HookCompute();
            }
            """);

        var report = new BuildPipeline().Build(preparedProfilePath, csproj, Path.Combine(fixture.DirectoryPath, "single-aio-out"));
        Assert.Equal(2, report.Bindings.Count);
        Assert.Contains(report.Bindings, b =>
            b.Target == "System.Int32 Example.Calculator::Compute()" &&
            b.Implementation == "System.Int32 AllInOne.Dispatcher::DispatchCompute()");
        Assert.Contains(report.Bindings, b =>
            b.Target == "System.Int32 Example.Calculator::Method2()" &&
            b.Implementation == "System.Int32 AdapterA.PatchImpl::HandleMethod2()");
        Assert.DoesNotContain(report.Bindings, b => b.Target.Contains("Method1", StringComparison.Ordinal));
        // Superseded adapter entries become ordinary internal helpers callable by the dispatcher.
        Assert.Contains(report.Helpers, h => h.Implementation == "System.Int32 AdapterA.PatchImpl::HookCompute()");
        Assert.Contains(report.Helpers, h => h.Implementation == "System.Int32 AdapterB.PatchImpl::HookCompute()");
    }

    [Fact]
    public void ManifestAndPatchTargetAttributeForSameTargetAndImplementationDeduplicateCleanly()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");
        var srcPath = Path.Combine(fixture.DirectoryPath, "DualPatch.cs");
        File.WriteAllText(srcPath, """
            using IFixPatch.Annotations;

            namespace DualPatch;

            public static class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), ExpectedSlot = 3)]
                public static int HookCompute() => 55;
            }
            """);
        var manifestPath = Path.Combine(fixture.DirectoryPath, "patch.json");
        BuildJson.Save(manifestPath, new PatchManifest
        {
            Name = "dual",
            AssemblyName = "DualPatch",
            Sources = [srcPath],
            Patches = [new PatchBinding
            {
                Target = "System.Int32 Example.Calculator::Compute()",
                Implementation = "System.Int32 DualPatch.PatchImpl::HookCompute()",
            }],
        });

        var report = new BuildPipeline().Build(preparedProfilePath, manifestPath, Path.Combine(fixture.DirectoryPath, "dual-out"));
        var binding = Assert.Single(report.Bindings);
        Assert.Equal(3, binding.NativeSlot);
    }

    [Fact]
    public void IFixConstantAndMsbuildPropertiesGenerateTypedConstantsWithoutLeakingIntermediateFiles()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "ConstPropPatch")).FullName;
        var csproj = Path.Combine(projDir, "ConstPropPatch.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <ItemGroup>
                <IFixConstant Include="ConstPropPatch.PatchImpl.BuildId" Value="$(CaptureBuildId)" />
                <IFixConstant Include="ConstPropPatch.OtherImpl.SecretId" Value="$(CaptureBuildId)" Accessibility="private" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projDir, "PatchImpl.cs"), """
            using IFixPatch.Annotations;

            namespace ConstPropPatch;

            public static partial class PatchImpl
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int HookCompute() => BuildId.Length + OtherImpl.GetLen();
            }

            public static partial class OtherImpl
            {
                public static int GetLen() => SecretId.Length;
            }
            """);

        var opts = new ProjectBuildOptions
        {
            Properties = new Dictionary<string, string> { ["CaptureBuildId"] = "abc\"123;def" },
        };
        var report = new BuildPipeline().Build(preparedProfilePath, csproj, Path.Combine(fixture.DirectoryPath, "constprop-out"), opts);
        Assert.Single(report.Bindings);
        Assert.DoesNotContain(report.Sources, s => s.Path.EndsWith("IFixConstants.g.cs", StringComparison.Ordinal));

        using var impl = AssemblyDefinition.ReadAssembly(report.ImplementationAssembly, new ReaderParameters { InMemory = true });
        var buildIdField = impl.MainModule.GetType("ConstPropPatch.PatchImpl").Fields.Single(f => f.Name == "BuildId");
        Assert.Equal("abc\"123;def", buildIdField.Constant);
    }

    [Fact]
    public void DeterministicCompileOrderProducesByteIdenticalOutputsRegardlessOfCompileDeclarationOrder()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Prepare();
        var preparedProfilePath = Path.Combine(fixture.DirectoryPath, "prepared", "prepared-profile.json");

        var sharedSrc = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "shared-src")).FullName;
        File.WriteAllText(Path.Combine(sharedSrc, "Z_file.cs"), "namespace OrderTest; public static class ZHelper { public static int Z() => 1; }\n");
        File.WriteAllText(Path.Combine(sharedSrc, "A_file.cs"), "namespace OrderTest; public static class AHelper { public static int A() => 2; }\n");
        File.WriteAllText(Path.Combine(sharedSrc, "_Lead.cs"), "namespace OrderTest; public static class LeadHelper { public static int L() => 3; }\n");
        File.WriteAllText(Path.Combine(sharedSrc, "Entry.cs"), """
            using IFixPatch.Annotations;
            namespace OrderTest;
            public static class Entry
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute))]
                public static int ComputeHook() => AHelper.A() + ZHelper.Z() + LeadHelper.L();
            }
            """);

        var projADir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "OrderA")).FullName;
        var projA = Path.Combine(projADir, "OrderPatch.csproj");
        const string order1 = """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <PropertyGroup>
                <EnableDefaultItems>false</EnableDefaultItems>
                <AssemblyName>OrderPatch</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="../shared-src/Z_file.cs" />
                <Compile Include="../shared-src/Entry.cs" />
                <Compile Include="../shared-src/_Lead.cs" />
                <Compile Include="../shared-src/A_file.cs" />
              </ItemGroup>
            </Project>
            """;
        const string order2 = """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <PropertyGroup>
                <EnableDefaultItems>false</EnableDefaultItems>
                <AssemblyName>OrderPatch</AssemblyName>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="../shared-src/A_file.cs" />
                <Compile Include="../shared-src/_Lead.cs" />
                <Compile Include="../shared-src/Entry.cs" />
                <Compile Include="../shared-src/Z_file.cs" />
              </ItemGroup>
            </Project>
            """;

        // 1. Same directory with reversed Compile declaration order -> byte-identical impl, grafted, and process_cfg.
        File.WriteAllText(projA, order1);
        var reportA1 = new BuildPipeline().Build(preparedProfilePath, projA, Path.Combine(fixture.DirectoryPath, "order-out-a1"));
        File.WriteAllText(projA, order2);
        var reportA2 = new BuildPipeline().Build(preparedProfilePath, projA, Path.Combine(fixture.DirectoryPath, "order-out-a2"));

        Assert.Equal(reportA1.ImplementationAssemblySha256, reportA2.ImplementationAssemblySha256);
        Assert.Equal(reportA1.GraftedAssemblySha256, reportA2.GraftedAssemblySha256);
        Assert.Equal(reportA1.ProcessConfigSha256, reportA2.ProcessConfigSha256);

        // 2. Different checkout directory with reversed order -> byte-identical grafted assembly & process_cfg
        // (the exact inputs consumed by InjectFix to emit patch.bytes).
        var projBDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "OrderB")).FullName;
        var projB = Path.Combine(projBDir, "OrderPatch.csproj");
        File.WriteAllText(projB, order2);
        var reportB = new BuildPipeline().Build(preparedProfilePath, projB, Path.Combine(fixture.DirectoryPath, "order-out-b"));

        Assert.Equal(reportA1.GraftedAssemblySha256, reportB.GraftedAssemblySha256);
        Assert.Equal(reportA1.ProcessConfigSha256, reportB.ProcessConfigSha256);
    }
}
