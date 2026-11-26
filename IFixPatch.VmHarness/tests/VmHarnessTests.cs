using IFixPatch.Core;
using IFixPatch.Core.Tests;

namespace IFixPatch.VmHarness.Tests;

public sealed class VmHarnessTests
{
    [Fact]
    public void GeneratesCompleteInstructionSourceFromCanonicalOrCustomOpcodeMap()
    {
        var canonical = VmRuntimeBuilder.GenerateInstructionSource(null, 0x1234UL);
        Assert.Contains("INSTRUCTION_FORMAT_MAGIC = 4660UL;", canonical);
        Assert.Contains("StackSpace = 180,", canonical);
        Assert.Contains("public enum ExceptionHandlerType", canonical);

        var custom = VmRuntimeBuilder.GenerateInstructionSource(PatchTestData.Map(), 99UL);
        Assert.Contains("StackSpace = 100,", custom);
        Assert.Contains("Ldc_I4 = 107,", custom);
    }

    [Fact]
    public void InstrumentsUpstreamVirtualMachineWithSingleReadOnlyObserverLine()
    {
        const string fakeVm = """
            namespace IFix.Core {
              class VirtualMachine {
                void Execute() {
                    switch (code) {
                        case Code.Nop: break;
                    }
                }
              }
            }
            """;

        var instrumented = VmRuntimeBuilder.InstrumentVirtualMachineSource(fakeVm, enableObserver: true);
        Assert.Contains("VmObserver.OnStep(this, methodIndex, (int)(pc - pcb), code, pc->Operand, (int)(evaluationStackPointer - evaluationStackBase));", instrumented);
        Assert.Equal(fakeVm, VmRuntimeBuilder.InstrumentVirtualMachineSource(fakeVm, enableObserver: false));

        Assert.Throws<InvalidDataException>(() => VmRuntimeBuilder.InstrumentVirtualMachineSource("no dispatch here", true));
        Assert.Throws<InvalidDataException>(() => VmRuntimeBuilder.InstrumentVirtualMachineSource("switch (code) {} switch (code) {}", true));
    }

    [Fact]
    public async Task ExecutesPatchAndMergedPatchInsideRealUpstreamVirtualMachineWhenUpstreamRootIsAvailable()
    {
        var upstreamRoot = LocateUpstreamInjectFix();
        if (upstreamRoot is null)
            return; // Self-contained offline runs pass without an external vendor checkout.

        var tempDir = Directory.CreateTempSubdirectory("ifix-vmharness-test-").FullName;
        try
        {
            var map = PatchTestData.Map();
            var build = await VmRuntimeBuilder.BuildRuntimeAsync(new VmRuntimeBuildOptions
            {
                InjectFixRoot = upstreamRoot,
                OpCodeMap = map,
                Magic = 0x123456789ABCDEF0UL,
            }, tempDir);
            Assert.False(build.FromCache);
            Assert.True(File.Exists(build.RuntimeAssemblyPath));

            // Second build hits content-addressed cache
            var cached = await VmRuntimeBuilder.BuildRuntimeAsync(new VmRuntimeBuildOptions
            {
                InjectFixRoot = upstreamRoot,
                OpCodeMap = map,
                Magic = 0x123456789ABCDEF0UL,
            }, tempDir);
            Assert.True(cached.FromCache);
            Assert.Equal(build.RuntimeAssemblyPath, cached.RuntimeAssemblyPath);

            // Merge two patches and execute both methods inside the REAL upstream VirtualMachine!
            var a = PatchTestData.Patch();
            a.StaticFields.Add(new StaticFieldEntry { FieldTypeId = 1, CctorId = -1 }); // uninitialized Int32 static slot
            a.Methods[0].Code =
            [
                PatchTestData.Op("StackSpace", 2),
                PatchTestData.Op("Ldc_I4", 42),
                PatchTestData.Op("Ret", 1),
            ];

            var b = PatchTestData.Patch();
            b.FixList[0] = new FixEntry { MethodId = 0, Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Second" } };
            b.Methods[0].Code =
            [
                PatchTestData.Op("StackSpace", 2),
                PatchTestData.Op("Ldc_I4", 77),
                PatchTestData.Op("Ret", 1),
            ];

            var merged = PatchMerger.Merge([a, b], map).Merged;

            using var session = VmHarnessSession.Open(build.RuntimeAssemblyPath, merged, map);
            var idA = session.FindMethodByFixName("Value");
            var idB = session.FindMethodByFixName("Second");
            Assert.Equal(42, session.InvokeInt32(idA));
            Assert.Equal(77, session.InvokeInt32(idB));

            var probe = session.GetProbeSnapshot();
            Assert.Equal(4, probe.Steps);
            Assert.True(probe.PeakStackDepth >= 1);
            Assert.Empty(probe.MissingExterns);
            Assert.Empty(probe.NullStaticValueSlots);
            Assert.Contains($"method#{idA}", probe.CallTrace);
            Assert.Contains($"method#{idB}", probe.CallTrace);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string? LocateUpstreamInjectFix()
    {
        var env = Environment.GetEnvironmentVariable("IFIX_UPSTREAM_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "Source", "VSProj", "Src", "Core", "VirtualMachine.cs")))
            return Path.GetFullPath(env);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var vendor = Path.Combine(dir.FullName, "vendor", "InjectFix");
            if (File.Exists(Path.Combine(vendor, "Source", "VSProj", "Src", "Core", "VirtualMachine.cs")))
                return vendor;
        }
        return null;
    }
}
