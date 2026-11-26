using System.Reflection;
using System.Text.Json;
using IFixPatch.Core;
using IFixPatch.Build;
using Mono.Cecil;
using CecilFieldAttributes = Mono.Cecil.FieldAttributes;

namespace IFixPatch.Cli.Tests;

public sealed class PackAndInspectTests : IClassFixture<BackendProcessFixture>
{
    private readonly BackendProcessFixture _backend;
    public PackAndInspectTests(BackendProcessFixture backend) => _backend = backend;

    [Fact]
    public async Task InspectReportsSummaryMethodsFieldsBridgesAndWrappersInTextAndJson()
    {
        using var fixture = new InjectedTargetFixture();
        fixture.Change(module =>
        {
            var bridge = module.GetType("IFix.ILFixInterfaceBridge");
            bridge.Interfaces.Add(new InterfaceImplementation(new TypeReference("System", "IDisposable", module, module.TypeSystem.CoreLibrary)));
            var wrapper = module.GetType("IFix.ILFixDynamicMethodWrapper");
            InjectedTargetFixture.Method(wrapper, "__Gen_Wrap_0", false, module.TypeSystem.Int32, module.TypeSystem.Int32);
        });
        var prepared = fixture.Prepare();
        var profilePath = Path.Combine(Path.GetDirectoryName(prepared.CleanAssemblyPath)!, "..", "prepared-profile.json");

        var summary = await CliTestHelper.Invoke("target", "inspect", profilePath);
        Assert.Equal(0, summary.ExitCode);
        Assert.Contains("Example.Game", summary.Output);
        Assert.Contains("bridge interfaces: 1", summary.Output);
        Assert.Contains("dynamic wrappers: 1", summary.Output);

        var query = await CliTestHelper.Invoke("target", "inspect", profilePath, "--methods", "Compute", "--fields", "Offset", "--bridges", "--wrappers", "--json");
        Assert.Equal(0, query.ExitCode);
        using var doc = JsonDocument.Parse(query.Output);
        var method = Assert.Single(doc.RootElement.GetProperty("methods").EnumerateArray());
        Assert.Equal("System.Int32 Example.Calculator::Compute()", method.GetProperty("signature").GetString());
        Assert.Equal(3, method.GetProperty("nativeSlot").GetInt32());
        var field = Assert.Single(doc.RootElement.GetProperty("fields").EnumerateArray());
        Assert.Equal("Offset", field.GetProperty("name").GetString());
        Assert.Equal("System.IDisposable", Assert.Single(doc.RootElement.GetProperty("bridgeInterfaces").EnumerateArray()).GetString());
        Assert.Equal("__Gen_Wrap_0", Assert.Single(doc.RootElement.GetProperty("dynamicWrappers").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task ScaffoldGeneratesInstanceAndStaticStubsWithBindings()
    {
        using var fixture = new InjectedTargetFixture();
        fixture.Change(module =>
        {
            var calc = module.GetType("Example.Calculator");
            InjectedTargetFixture.Method(calc, "Add", false, module.TypeSystem.Int32, module.TypeSystem.Int32);
            var map = module.GetType("IFix.IDMAP0");
            map.Fields.Add(new FieldDefinition("Example-Calculator-Add0",
                CecilFieldAttributes.Public | CecilFieldAttributes.Static | CecilFieldAttributes.Literal | CecilFieldAttributes.HasDefault, map) { Constant = 99 });
        });
        var prepared = fixture.Prepare();
        var profilePath = Path.Combine(Path.GetDirectoryName(prepared.CleanAssemblyPath)!, "..", "prepared-profile.json");

        var result = await CliTestHelper.Invoke("source", "scaffold", profilePath, "--signature", "System.Int32 Example.Calculator::Add(System.Int32)", "--namespace", "MyPatch", "--class", "Hooks");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("namespace MyPatch", result.Output);
        Assert.Contains("public static int Add(Example.Calculator self, int arg0)", result.Output);
        Assert.Contains("IDMAP slot 99", result.Output);
        Assert.Contains("System.Int32 MyPatch.Hooks::Add(Example.Calculator,System.Int32)", result.Output);
    }

    [Fact]
    public async Task VerifyReportsNestedFinallyHazardsAndExtraMetadataDirectoryFailures()
    {
        using var fixture = new PreparedProfileFixture();
        fixture.Patch.Methods[0].Code =
        [
            new() { Code = 10, Operand = 1 },
            new() { Code = 20, Operand = 1 },
            new() { Code = 20, Operand = 2 },
            new() { Code = 20, Operand = 3 },
            new() { Code = 20, Operand = 4 },
            new() { Code = 30, Operand = 1 },
        ];
        fixture.Patch.Methods[0].Handlers.Add(new Eh { HandlerType = 2, CatchTypeId = -1, TryStart = 1, TryEnd = 2, HandlerStart = 2, HandlerEnd = 5 });
        fixture.Patch.Methods[0].Handlers.Add(new Eh { HandlerType = 2, CatchTypeId = -1, TryStart = 2, TryEnd = 3, HandlerStart = 3, HandlerEnd = 4 });
        fixture.Save();

        var emptyArchDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "arm64-empty")).FullName;
        var result = await CliTestHelper.Invoke("patch", "verify", fixture.PatchPath, "--target", fixture.ProfilePath, "--metadata-dir", emptyArchDir);
        Assert.Equal(2, result.ExitCode);
        using var report = JsonDocument.Parse(File.ReadAllText(fixture.PatchPath + ".verify.json"));
        Assert.Contains(report.RootElement.GetProperty("hazards").EnumerateArray(), h => h.GetProperty("rule").GetString() == "nested-finally");
        Assert.Equal(2, report.RootElement.GetProperty("metadataAudits").GetArrayLength());
        Assert.Contains(report.RootElement.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains("nested-finally"));
        Assert.Contains(report.RootElement.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains(emptyArchDir));
    }

    [Fact]
    public async Task PackOrchestratesPipelineAndReusesCachedPrepareAndAdapterOnSecondRun()
    {
        using var fixture = new InjectedTargetFixture();
        var sourcePath = Path.Combine(fixture.DirectoryPath, "Patch.cs");
        File.WriteAllText(sourcePath, "namespace Patch { public static class Replacement { public static int Compute() => 42; } }");
        var manifestPath = Path.Combine(fixture.DirectoryPath, "patch.json");
        SourceBuilderJson.Save(manifestPath, new PatchManifest
        {
            Name = "pack-test",
            AssemblyName = "PackImpl",
            Sources = [sourcePath],
            Patches = [new() { Target = "System.Int32 Example.Calculator::Compute()", Implementation = "System.Int32 Patch.Replacement::Compute()" }],
        });

        // Build a synthetic IFix backend that writes a valid patch matching InjectedTargetFixture.
        var stubDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "pack-backend")).FullName;
        var templatePatch = Path.Combine(stubDir, "template.bytes");
        var preparedTemp = new AssemblyPreparer().Prepare(fixture.ProfilePath, Path.Combine(stubDir, "seed-prep"));
        var seedPatch = new PatchFile
        {
            FullyParsed = true,
            Magic = 0x123456789UL,
            InterfaceBridgeType = "IFix.ILFixInterfaceBridge, " + preparedTemp.TargetAssemblyIdentity,
            WrapperManagerType = "IFix.WrappersManagerImpl, " + preparedTemp.TargetAssemblyIdentity,
            IdMapSuffix = ", " + preparedTemp.TargetAssemblyIdentity,
            ExternTypes = ["Example.Calculator, " + preparedTemp.TargetAssemblyIdentity],
            Methods = [new() { Id = 0, Code = [new() { Code = 180, Operand = 1 }, new() { Code = 9, Operand = 42 }, new() { Code = 18, Operand = 1 }] }],
            FixList = [new() { MethodId = 0, Method = new() { DeclaringTypeId = 0, Name = "Compute" } }],
        };
        PatchWriter.WriteFile(templatePatch, seedPatch);

        var adapterProj = Path.Combine(stubDir, "PackAdapter.csproj");
        File.WriteAllText(adapterProj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>IFix</AssemblyName><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(stubDir, "Program.cs"), $$"""
            File.Copy({{JsonSerializer.Serialize(templatePatch)}}, args[5], true);
            Console.WriteLine("pack stub completed");
            return 0;
            """);

        var workDir = Path.Combine(fixture.DirectoryPath, "pack-work");
        var outputPatch = Path.Combine(fixture.DirectoryPath, "out", "packed.bytes");

        var first = await CliTestHelper.Invoke("source", "pack", fixture.ProfilePath, manifestPath, "-o", outputPatch, "--work-dir", workDir, "--project", adapterProj, "--injectfix-root", stubDir);
        Assert.Equal(0, first.ExitCode);
        Assert.Empty(first.Error);
        Assert.Contains("prepared:", first.Output);
        Assert.Contains("adapter:", first.Output);
        Assert.Contains("verified:", first.Output);
        Assert.True(File.Exists(outputPatch));
        Assert.True(File.Exists(outputPatch + ".verify.json"));
        Assert.True(File.Exists(outputPatch + ".provenance.json"));
        using (var prov = JsonDocument.Parse(File.ReadAllText(outputPatch + ".provenance.json")))
        {
            Assert.True(prov.RootElement.GetProperty("verified").GetBoolean());
            Assert.Single(prov.RootElement.GetProperty("bindings").EnumerateArray());
        }

        var second = await CliTestHelper.Invoke("source", "pack", fixture.ProfilePath, manifestPath, "-o", outputPatch, "--work-dir", workDir, "--project", adapterProj, "--injectfix-root", stubDir);
        Assert.Equal(0, second.ExitCode);
        Assert.Empty(second.Error);
        Assert.Contains("prepare: cached", second.Output);
        Assert.Contains("adapter: cached", second.Output);
        Assert.Contains("verified:", second.Output);
        Assert.Contains("provenance:", second.Output);
    }

    [Fact]
    public async Task DiffCommandComparesTwoBuildReportsInTextAndJson()
    {
        using var fixture = new PreparedProfileFixture();
        var leftPath = Path.Combine(fixture.DirectoryPath, "left-report.json");
        var rightPath = Path.Combine(fixture.DirectoryPath, "right-report.json");
        SourceBuilderJson.Save(leftPath, new BuildReport
        {
            Bindings = [new() { Target = "System.Int32 Example.Counter::Value()", NativeSlot = 10, ResultInstructionCount = 4 }],
            Helpers = [new() { Implementation = "System.Int32 Patch::OldHelper()" }],
            Size = new PatchSizeReport { EvaluationStackLimit = 10240, DeepestChainSlots = 12, DeepestChainPercent = 0.12 },
        });
        SourceBuilderJson.Save(rightPath, new BuildReport
        {
            Bindings =
            [
                new() { Target = "System.Int32 Example.Counter::Value()", NativeSlot = 11, ResultInstructionCount = 8 },
                new() { Target = "System.Void Example.Counter::Extra()", NativeSlot = 20, ResultInstructionCount = 2 },
            ],
            Helpers =
            [
                new() { Implementation = "System.Int32 Patch::OldHelper()" },
                new() { Implementation = "System.Int32 Patch::NewHelper()" },
            ],
            GenericInstances = [new() { Instance = "System.Collections.Generic.List`1<System.Int32>", Proven = false }],
            Size = new PatchSizeReport { EvaluationStackLimit = 10240, DeepestChainSlots = 30, DeepestChainPercent = 0.29 },
        });

        var text = await CliTestHelper.Invoke("source", "diff", leftPath, rightPath);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("slot changed: System.Int32 Example.Counter::Value(): 10 -> 11", text.Output);
        Assert.Contains("+ binding: System.Void Example.Counter::Extra()", text.Output);
        Assert.Contains("newly unproven generic", text.Output);

        var json = await CliTestHelper.Invoke("source", "diff", leftPath, rightPath, "--json");
        Assert.Equal(0, json.ExitCode);
        using var doc = JsonDocument.Parse(json.Output);
        Assert.Single(doc.RootElement.GetProperty("bindings").GetProperty("slotChanges").EnumerateArray());
        Assert.Equal(1, doc.RootElement.GetProperty("helpers").GetProperty("delta").GetInt32());
        Assert.Equal(18, doc.RootElement.GetProperty("evaluationStack").GetProperty("deltaSlots").GetInt32());
        Assert.Single(doc.RootElement.GetProperty("genericInstances").GetProperty("newlyUnproven").EnumerateArray());
    }

}
