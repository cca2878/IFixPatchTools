using System.Text.Json;
using IFixPatch.Core;
using IFixPatch.Decompile.Tests;

namespace IFixPatch.Cli.Tests;

public sealed class UnifiedCliTests
{
    [Theory]
    [InlineData("")]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task RootHelpListsTargetPatchAndSourceCommandGroups(string arg)
    {
        var result = await CliTestHelper.Invoke(arg.Length == 0 ? [] : [arg]);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("target", result.Output);
        Assert.Contains("patch", result.Output);
        Assert.Contains("source", result.Output);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task PatchVerifyWorksDirectlyAgainstADummyDllDirectoryWithoutPreparedProfile()
    {
        using var fixture = new InjectedTargetFixture();
        var dummyDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "dummy_dll")).FullName;
        File.Copy(fixture.TargetPath, Path.Combine(dummyDir, "Example.Game.dll"));
        File.Copy(fixture.RuntimePath, Path.Combine(dummyDir, "IFix.Core.dll"));
        var prepared = fixture.Prepare();
        var patchPath = Path.Combine(fixture.DirectoryPath, "standalone.bytes");
        var patch = new PatchFile
        {
            FullyParsed = true,
            Magic = 0x123456789UL,
            InterfaceBridgeType = "IFix.ILFixInterfaceBridge, " + prepared.TargetAssemblyIdentity,
            WrapperManagerType = "IFix.WrappersManagerImpl, " + prepared.TargetAssemblyIdentity,
            IdMapSuffix = ", " + prepared.TargetAssemblyIdentity,
            ExternTypes = ["Example.Calculator, " + prepared.TargetAssemblyIdentity],
            Methods = [new() { Id = 0, Code = [new() { Code = 180, Operand = 1 }, new() { Code = 9, Operand = 42 }, new() { Code = 18, Operand = 1 }] }],
            FixList = [new() { MethodId = 0, Method = new() { DeclaringTypeId = 0, Name = "Compute" } }],
        };
        PatchWriter.WriteFile(patchPath, patch);

        var result = await CliTestHelper.Invoke("patch", "verify", patchPath, "--target", dummyDir, "--json");
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        Assert.Empty(result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("byteIdenticalRoundTrip").GetBoolean());
        Assert.Empty(doc.RootElement.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public async Task TargetInspectAcceptsRawDummyDllDirectoryWithAutoDiscoveryAndCache()
    {
        using var fixture = new InjectedTargetFixture();
        var cacheDir = Path.Combine(fixture.DirectoryPath, "auto-cache");

        var first = await CliTestHelper.Invoke("target", "inspect", fixture.DirectoryPath, "--cache-dir", cacheDir, "--methods", "Compute", "--json");
        Assert.Equal(0, first.ExitCode);
        Assert.Empty(first.Error);
        using var doc = JsonDocument.Parse(first.Output);
        var method = Assert.Single(doc.RootElement.GetProperty("methods").EnumerateArray());
        Assert.Equal(3, method.GetProperty("nativeSlot").GetInt32());
        Assert.True(Directory.Exists(cacheDir));
    }

    [Fact]
    public async Task PatchDisasmMethodFilterAndEditableInternStringsRoundTripViaAssemble()
    {
        using var f = new DecompilerFixture();
        var mapPath = Path.Combine(f.DirectoryPath, "opcodes.txt");
        f.SaveMap(mapPath);
        var patch = f.Patch();
        patch.InternStrings.Add("before");
        f.Method(patch, f.Op("StackSpace", 1), f.Op("Ldstr", 0), f.Op("Pop"), f.Op("Ldc_I4", 1), f.Op("Ret", 1));
        f.Method(patch, f.Op("StackSpace", 1), f.Op("Ldc_I4", 2), f.Op("Ret", 1));
        f.Fix(patch, 0, "ReadA");
        f.Fix(patch, 1, "ReadB");
        var basePath = Path.Combine(f.DirectoryPath, "base.bytes");
        PatchWriter.WriteFile(basePath, patch);

        var disasm = await CliTestHelper.Invoke("patch", "disasm", basePath, "--opcode-map", mapPath, "--method", "ReadA");
        Assert.Equal(0, disasm.ExitCode);
        Assert.Contains("; fix: Example.Calculator::ReadA()", disasm.Output);
        Assert.DoesNotContain(".method #1", disasm.Output);
        Assert.DoesNotContain(".meta ", disasm.Output);
        Assert.DoesNotContain(".intern_strings ", disasm.Output);

        var editedIl = disasm.Output.Replace("str#0", "\"after\"");
        var ilPath = Path.Combine(f.DirectoryPath, "edited.il");
        File.WriteAllText(ilPath, editedIl);
        var outPath = Path.Combine(f.DirectoryPath, "out.bytes");

        var assemble = await CliTestHelper.Invoke("patch", "assemble", ilPath, "--base", basePath, "--opcode-map", mapPath, "-o", outPath);
        Assert.Equal(0, assemble.ExitCode);
        var rebuilt = PatchReader.ReadFile(outPath);
        Assert.Equal(["before", "after"], rebuilt.InternStrings);
        Assert.Equal(1, rebuilt.Methods[0].Code[1].Operand);
        Assert.Equal(2, rebuilt.Methods[1].Code[1].Operand);
    }

    [Fact]
    public async Task PatchMergeAndTargetDiffWorkEndToEndViaCli()
    {
        using var f = new DecompilerFixture();
        var mapPath = Path.Combine(f.DirectoryPath, "opcodes.txt");
        f.SaveMap(mapPath);

        var left = f.Patch();
        left.InternStrings.Add("left");
        f.Method(left, f.Op("StackSpace", 1), f.Op("Ldstr", 0), f.Op("Pop"), f.Op("Ldc_I4", 10), f.Op("Ret", 1));
        f.Fix(left, 0, "ReadA");

        var right = f.Patch();
        right.InternStrings.Add("right");
        f.Method(right, f.Op("StackSpace", 1), f.Op("Ldstr", 0), f.Op("Pop"), f.Op("Ldc_I4", 20), f.Op("Ret", 1));
        f.Fix(right, 0, "ReadB");

        var leftPath = Path.Combine(f.DirectoryPath, "left.bytes");
        var rightPath = Path.Combine(f.DirectoryPath, "right.bytes");
        var mergedPath = Path.Combine(f.DirectoryPath, "merged.bytes");
        PatchWriter.WriteFile(leftPath, left);
        PatchWriter.WriteFile(rightPath, right);

        var merge = await CliTestHelper.Invoke("patch", "merge", leftPath, rightPath, "--opcode-map", mapPath, "-o", mergedPath);
        Assert.Equal(0, merge.ExitCode);
        var merged = PatchReader.ReadFile(mergedPath);
        Assert.Equal(2, merged.FixList.Count);
        Assert.Equal(["left", "right"], merged.InternStrings);

        // target diff via CLI
        using var t1 = new InjectedTargetFixture();
        using var t2 = new InjectedTargetFixture();
        t2.Change(module => module.GetType("IFix.IDMAP0").Fields.Single(x => x.Name == "Example-Calculator-Compute0").Constant = 55);
        var cache = Path.Combine(t1.DirectoryPath, "diff-cache");
        var diff = await CliTestHelper.Invoke("target", "diff", t1.DirectoryPath, t2.DirectoryPath, "--cache-dir", cache, "--json");
        Assert.Equal(0, diff.ExitCode);
        using var doc = JsonDocument.Parse(diff.Output);
        var slotChange = Assert.Single(doc.RootElement.GetProperty("slotChanges").EnumerateArray());
        Assert.Equal(3, slotChange.GetProperty("leftSlot").GetInt32());
        Assert.Equal(55, slotChange.GetProperty("rightSlot").GetInt32());
    }

    [Fact]
    public async Task SourceCompileSupportsCsprojDirectlyAgainstDummyDllDirectory()
    {
        using var fixture = new InjectedTargetFixture();
        var cacheDir = Path.Combine(fixture.DirectoryPath, "csproj-cache");
        var projDir = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "CliPatch")).FullName;
        var csproj = Path.Combine(projDir, "CliPatch.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />
              <ItemGroup>
                <IFixConstant Include="CliPatch.Hook.BuildId" Value="$(CaptureBuildId)" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projDir, "Hook.cs"), """
            using IFixPatch.Annotations;

            namespace CliPatch;

            public static partial class Hook
            {
                [PatchTarget(typeof(Example.Calculator), nameof(Example.Calculator.Compute), ExpectedSlot = 3)]
                public static int ComputeHook() => BuildId.Length;
            }
            """);
        var outDir = Path.Combine(fixture.DirectoryPath, "cli-compile-out");
        var result = await CliTestHelper.Invoke(
            "source", "compile", fixture.DirectoryPath, csproj, "-o", outDir, "--cache-dir", cacheDir, "-p", "CaptureBuildId=deadbeef");
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        Assert.True(File.Exists(Path.Combine(outDir, "build-report.json")));
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "build-report.json")));
        var binding = Assert.Single(report.RootElement.GetProperty("bindings").EnumerateArray());
        Assert.Equal("System.Int32 Example.Calculator::Compute()", binding.GetProperty("target").GetString());
        Assert.Equal(3, binding.GetProperty("nativeSlot").GetInt32());

        // Passing -p on a patch.json manifest is rejected clearly.
        var badManifest = Path.Combine(fixture.DirectoryPath, "dummy.json");
        File.WriteAllText(badManifest, "{}");
        var badProp = await CliTestHelper.Invoke(
            "source", "compile", fixture.DirectoryPath, badManifest, "-o", Path.Combine(fixture.DirectoryPath, "bad-out"), "--cache-dir", cacheDir, "-p", "Foo=Bar");
        Assert.NotEqual(0, badProp.ExitCode);
        Assert.Contains("--property", badProp.Error);
    }
}
