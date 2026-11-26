using Mono.Cecil;

namespace IFixPatch.Core.Tests;

public sealed class LoaderMetadataTests
{
    [Fact]
    public void AcceptsMatchingExternTypesMethodsAndFieldsAcrossInheritance()
    {
        using var dir = new TemporaryDirectory();
        BuildTargetAssemblies(dir.Path);
        using var metadata = new DummyDllSource(dir.Path);
        var patch = BasePatch();
        patch.ExternTypes.Add("Example.Derived, Sample.Game");
        patch.ExternTypes.Add("Example.Base, Sample.Game");
        patch.ExternTypes.Add("Example.Arg, Sample.Game");
        patch.ExternMethods.Add(new ExternMethodSig { DeclaringTypeId = 0, Name = "Work", Params = [new() { TypeId = 2 }] });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "ProtectedBaseField" });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "PrivateDerivedField" });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "AddedRuntimeField", IsNew = true, FieldTypeId = 2, CctorId = -1 });
        patch.FixList.Add(new FixEntry { MethodId = 0, Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Entry" } });

        var report = PatchMetadataAudit.Audit(patch, metadata);
        Assert.True(report.IsClean);
        Assert.Empty(report.Errors);
        Assert.Empty(report.ReturnTypeAmbiguities);
        Assert.Equal(3, report.Types);
        Assert.Equal(1, report.ExternMethods);
        Assert.Equal(1, report.Fixes);
        Assert.Equal(3, report.Fields);
    }

    [Fact]
    public void RejectsMissingTypesAndWrongAssemblyOwnership()
    {
        using var dir = new TemporaryDirectory();
        BuildTargetAssemblies(dir.Path);
        using var metadata = new DummyDllSource(dir.Path);
        var patch = BasePatch();
        patch.ExternTypes.Add("Example.Derived, Other.Assembly");
        patch.ExternTypes.Add("Example.Missing, Sample.Game");

        var report = PatchMetadataAudit.Audit(patch, metadata);
        Assert.False(report.IsClean);
        Assert.Equal(2, report.Errors.Count);
        Assert.All(report.Errors, issue => Assert.Equal("type", issue.Section));
    }

    [Fact]
    public void RejectsInheritedMethodAsNonDeclaredAndPrivateOrStaticInheritedFields()
    {
        using var dir = new TemporaryDirectory();
        BuildTargetAssemblies(dir.Path);
        using var metadata = new DummyDllSource(dir.Path);
        var patch = BasePatch();
        patch.ExternTypes.Add("Example.Derived, Sample.Game");
        // BaseOnly is declared on Example.Base, not Example.Derived (Native readMethod uses DeclaredOnly).
        patch.ExternMethods.Add(new ExternMethodSig { DeclaringTypeId = 0, Name = "BaseOnly" });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "PrivateBaseField" });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "StaticBaseField" });

        var report = PatchMetadataAudit.Audit(patch, metadata);
        Assert.False(report.IsClean);
        Assert.Contains(report.Errors, e => e.Section == "extern-method" && e.Reason.Contains("no exact declared method"));
        Assert.Equal(2, report.Errors.Count(e => e.Section == "field"));
    }

    [Fact]
    public void ReportsReturnTypeOverloadAmbiguityWithoutMarkingAsError()
    {
        using var dir = new TemporaryDirectory();
        BuildTargetAssemblies(dir.Path);
        using var metadata = new DummyDllSource(dir.Path);
        var patch = BasePatch();
        patch.ExternTypes.Add("Example.Derived, Sample.Game");
        patch.ExternTypes.Add("Example.Arg, Sample.Game");
        patch.ExternMethods.Add(new ExternMethodSig { DeclaringTypeId = 0, Name = "op_Explicit", Params = [new() { TypeId = 1 }] });

        var report = PatchMetadataAudit.Audit(patch, metadata);
        Assert.True(report.IsClean);
        var ambiguity = Assert.Single(report.ReturnTypeAmbiguities);
        Assert.Equal("extern-method", ambiguity.Section);
        Assert.Equal(2, ambiguity.Candidates.Length);
    }

    [Fact]
    public void MatchesGenericInstanceMethodParametersAndRejectsOutOfRangeIndices()
    {
        using var dir = new TemporaryDirectory();
        BuildTargetAssemblies(dir.Path);
        using var metadata = new DummyDllSource(dir.Path);
        var patch = BasePatch();
        patch.ExternTypes.Add("Example.Derived, Sample.Game");
        patch.ExternTypes.Add("Example.Arg, Sample.Game");
        patch.ExternMethods.Add(new ExternMethodSig
        {
            DeclaringTypeId = 0,
            Name = "GenericEcho",
            IsGenericInstance = true,
            GenericArgTypeIds = [1],
            Params = [new() { IsGeneric = true, GenericName = "!!0" }],
        });
        patch.ExternMethods.Add(new ExternMethodSig { DeclaringTypeId = 99, Name = "BadIndex" });

        var report = PatchMetadataAudit.Audit(patch, metadata);
        var error = Assert.Single(report.Errors);
        Assert.Equal(1, error.Index);
        Assert.Contains("out of range", error.Reason);
    }

    private static PatchFile BasePatch() => new()
    {
        FullyParsed = true,
        TrailingBytes = 0,
        Methods = [new() { Id = 0, Code = [new() { Code = 1, Operand = 0 }] }],
    };

    private static void BuildTargetAssemblies(string dir)
    {
        using var other = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Other.Assembly", new Version(1, 0)), "Other.Assembly", ModuleKind.Dll);
        other.Write(Path.Combine(dir, "Other.Assembly.dll"));

        using var game = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Sample.Game", new Version(1, 0)), "Sample.Game", ModuleKind.Dll);
        var m = game.MainModule;
        var arg = new TypeDefinition("Example", "Arg", TypeAttributes.Public, m.TypeSystem.Object);
        m.Types.Add(arg);

        var baseType = new TypeDefinition("Example", "Base", TypeAttributes.Public, m.TypeSystem.Object);
        baseType.Fields.Add(new FieldDefinition("ProtectedBaseField", FieldAttributes.Family, m.TypeSystem.Int32));
        baseType.Fields.Add(new FieldDefinition("PrivateBaseField", FieldAttributes.Private, m.TypeSystem.Int32));
        baseType.Fields.Add(new FieldDefinition("StaticBaseField", FieldAttributes.Public | FieldAttributes.Static, m.TypeSystem.Int32));
        baseType.Methods.Add(new MethodDefinition("BaseOnly", MethodAttributes.Public, m.TypeSystem.Void));
        m.Types.Add(baseType);

        var derived = new TypeDefinition("Example", "Derived", TypeAttributes.Public, baseType);
        derived.Fields.Add(new FieldDefinition("PrivateDerivedField", FieldAttributes.Private, m.TypeSystem.Int32));
        derived.Methods.Add(new MethodDefinition("Entry", MethodAttributes.Public, m.TypeSystem.Void));
        var work = new MethodDefinition("Work", MethodAttributes.Public, m.TypeSystem.Void);
        work.Parameters.Add(new ParameterDefinition(arg));
        derived.Methods.Add(work);

        var opInt = new MethodDefinition("op_Explicit", MethodAttributes.Public | MethodAttributes.Static, m.TypeSystem.Int32);
        opInt.Parameters.Add(new ParameterDefinition(arg));
        derived.Methods.Add(opInt);
        var opStr = new MethodDefinition("op_Explicit", MethodAttributes.Public | MethodAttributes.Static, m.TypeSystem.String);
        opStr.Parameters.Add(new ParameterDefinition(arg));
        derived.Methods.Add(opStr);

        var genericEcho = new MethodDefinition("GenericEcho", MethodAttributes.Public | MethodAttributes.Static, m.TypeSystem.Void);
        var tParam = new GenericParameter("T", genericEcho);
        genericEcho.GenericParameters.Add(tParam);
        genericEcho.Parameters.Add(new ParameterDefinition(tParam));
        derived.Methods.Add(genericEcho);

        m.Types.Add(derived);
        game.Write(Path.Combine(dir, "Sample.Game.dll"));
    }
}
