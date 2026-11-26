using Mono.Cecil;

namespace IFixPatch.Build.Tests;

public sealed class TargetResolverTests
{
    [Fact]
    public void DiscoversRuntimeAndTargetFromDummyDllDirectoryAndReusesContentAddressedCache()
    {
        using var fixture = new SyntheticTargetFixture();
        var cacheDir = Path.Combine(fixture.DirectoryPath, "cache");

        var first = TargetResolver.ResolvePrepared(fixture.DirectoryPath, new TargetResolveOptions { CacheDirectory = cacheDir });
        Assert.False(first.FromCache);
        Assert.Equal("Example.Game", first.Prepared.TargetAssemblyName);
        Assert.True(File.Exists(first.PreparedProfilePath));

        var second = TargetResolver.ResolvePrepared(fixture.DirectoryPath, new TargetResolveOptions { CacheDirectory = cacheDir });
        Assert.True(second.FromCache);
        Assert.Equal(first.PreparedProfilePath, second.PreparedProfilePath);

        // Passing the cached prepared-profile.json directly also resolves immediately
        var direct = TargetResolver.ResolvePrepared(first.PreparedProfilePath);
        Assert.True(direct.FromCache);
        Assert.Equal(first.Prepared.TargetAssemblyIdentity, direct.Prepared.TargetAssemblyIdentity);
    }

    [Fact]
    public void ProfileWithDummyDllDirectoryAutoDiscoversAssembliesAndNormalizesInvalidParameterNames()
    {
        using var fixture = new SyntheticTargetFixture();
        fixture.Change(module =>
        {
            var owner = module.GetType("Example.Calculator");
            var method = SyntheticTargetFixture.Method(owner, "AddBrokenParams", true, module.TypeSystem.Int32,
                module.TypeSystem.Int32, module.TypeSystem.Int32, module.TypeSystem.Int32);
            method.Parameters[0].Name = "";
            method.Parameters[1].Name = "1invalid-name";
            method.Parameters[2].Name = "p0"; // collides with normalized first parameter
        });

        var minimalProfile = Path.Combine(fixture.DirectoryPath, "target.json");
        SourceBuilderJson.Save(minimalProfile, new SourceBuilderProfile
        {
            DummyDllDirectory = ".",
        });

        var prepared = new AssemblyPreparer().Prepare(minimalProfile, Path.Combine(fixture.DirectoryPath, "out"));
        using var compileRef = AssemblyDefinition.ReadAssembly(prepared.CompileReferenceAssemblyPath);
        var normalized = compileRef.MainModule.GetType("Example.Calculator").Methods.Single(m => m.Name == "AddBrokenParams");
        var names = normalized.Parameters.Select(p => p.Name).ToArray();
        Assert.Equal(3, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(names, name => Assert.Matches(@"^[A-Za-z_][A-Za-z0-9_]*$", name));
    }

    [Fact]
    public void TargetInspectorAndBuildReportDiffWorkAsPureLibraryApis()
    {
        using var fixture = new SyntheticTargetFixture();
        var resolved = TargetResolver.ResolvePrepared(fixture.DirectoryPath, new TargetResolveOptions
        {
            CacheDirectory = Path.Combine(fixture.DirectoryPath, "cache"),
        });

        var summary = TargetInspector.Inspect(resolved.Prepared);
        Assert.Equal("Example.Game", summary.Summary.TargetAssembly.Split(',')[0]);
        Assert.True(summary.Summary.Methods > 0);
        Assert.True(summary.Summary.IdMapSlots > 0);

        var methods = TargetInspector.Inspect(resolved.Prepared, new TargetInspectQuery { MethodsPattern = "Compute" });
        Assert.Contains(methods.Methods!, m => m.Signature.Contains("Example.Calculator::Compute") && m.NativeSlot == 3);

        var scaffold = TargetInspector.Scaffold(resolved.Prepared, new ScaffoldOptions
        {
            TargetSignature = "System.Int32 Example.Calculator::Compute()",
            Namespace = "MyPatch",
            ClassName = "Hooks",
        });
        Assert.Equal(3, scaffold.NativeSlot);
        Assert.Contains("namespace MyPatch", scaffold.CSharpCode);
        Assert.Contains("public static int Compute()", scaffold.CSharpCode);

        var left = new BuildReport { Bindings = [new() { Target = "A", NativeSlot = 1, ResultInstructionCount = 10 }] };
        var right = new BuildReport { Bindings = [new() { Target = "A", NativeSlot = 2, ResultInstructionCount = 14 }, new() { Target = "B", NativeSlot = 5 }] };
        var diff = BuildReportDiff.Compare(left, right);
        Assert.Single(diff.Bindings.Added, "B");
        Assert.Single(diff.Bindings.SlotChanges, c => c.Target == "A" && c.LeftSlot == 1 && c.RightSlot == 2);
        Assert.Single(diff.Bindings.InstructionChanges, c => c.Target == "A" && c.Delta == 4);
    }
}
