using IFixPatch.Core;
using Mono.Cecil;
using TypeName = System.Reflection.Metadata.TypeName;

namespace IFixPatch.Build;

public sealed class BuildPatchVerifyOptions
{
    public string? BuildReportPath { get; set; }
    public IReadOnlyList<string> ExtraMetadataDirectories { get; set; } = [];
}

/// <summary>
/// Extends standalone IFixPatch.Core.PatchVerifier with PreparedProfile identity checks and
/// optional BuildReport helper/binding/type-graph provenance verification.
/// </summary>
public static class BuildPatchVerifier
{
    public static PatchVerificationReport Verify(
        PreparedProfile prepared,
        string patchPath,
        BuildPatchVerifyOptions? options = null)
    {
        options ??= new BuildPatchVerifyOptions();
        BuildPipeline.ValidatePrepared(prepared);
        patchPath = Path.GetFullPath(patchPath);
        var buildReport = options.BuildReportPath is null
            ? null
            : SourceBuilderJson.Load<BuildReport>(Path.GetFullPath(options.BuildReportPath));
        var expectedInternalMethods = buildReport is null || buildReport.HasTypeGraph
            ? (int?)null
            : buildReport.Helpers.Count;

        using var metadata = TargetResolver.CreateMetadata(prepared);
        var report = PatchVerifier.Verify(patchPath, metadata, new PatchVerifyOptions
        {
            ExpectedMagic = prepared.KnownPatchMagic,
            ExtraMetadataDirectories = options.ExtraMetadataDirectories,
        }, primaryMetadataLabel: "prepared");

        report.ExpectedInternalMethods = expectedInternalMethods;

        var patch = PatchReader.ReadFile(patchPath, metadata);
        try { InjectionLayout.Load(prepared).ValidatePatchIdentity(patch); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { report.Errors.Add(error.Message); }

        var internalMethods = report.InternalMethods;
        if (expectedInternalMethods is { } expected)
        {
            if (internalMethods != expected)
                report.Errors.Add(
                    $"Patch contains {internalMethods} internal methods but the build report grafted {expected} helpers; " +
                    "the difference is most likely a dummy member mistranslated into the VM.");
        }
        else if (buildReport is { HasTypeGraph: true })
        {
            var generationPath = patchPath + ".generation.json";
            if (!File.Exists(generationPath))
                report.Errors.Add("Type-graph patches require the generation report produced by generate.");
            else
            {
                var generation = SourceBuilderJson.Load<GenerationReport>(generationPath);
                if (generation.PatchSha256 != PathAndHash.Sha256(patchPath) ||
                    generation.BuildReportSha256 != PathAndHash.Sha256(Path.GetFullPath(options.BuildReportPath!)))
                    report.Errors.Add("Generation report does not match the patch or build report.");
                if (generation.Methods != patch.Methods.Count || generation.InternalMethods != internalMethods)
                    report.Errors.Add("Generated method inventory does not match the patch.");
            }
        }
        else if (internalMethods != 0)
        {
            report.Errors.Add(
                $"Patch contains {internalMethods} internal methods; " +
                "pass --build-report BUILD_REPORT.json so they can be reconciled against the grafted helpers.");
        }

        if (buildReport is not null && buildReport.Bindings.Count != 0)
        {
            try { ValidateBindings(patch, buildReport, metadata, prepared.TargetAssemblyIdentity); }
            catch (InvalidDataException error) { report.Errors.Add(error.Message); }
        }

        return report;
    }

    public static void ValidateBindings(PatchFile patch, BuildReport report, DummyDllSource metadata, string targetIdentity)
    {
        var actual = new List<string>();
        foreach (var fix in patch.FixList)
        {
            var declaring = patch.ExternTypes[fix.Method.DeclaringTypeId];
            var type = metadata.FindType(declaring) ?? throw new InvalidDataException("Missing fix declaring type: " + declaring);
            if (type.Module.Assembly.Name.FullName != targetIdentity)
                throw new InvalidDataException("Fix declaring type belongs to another assembly: " + declaring);
            var matches = type.Methods.Where(method => method.Name == fix.Method.Name && method.Parameters.Count == fix.Method.Params.Count &&
                method.Parameters.Zip(fix.Method.Params).All(pair => !pair.Second.IsGeneric &&
                    MatchesParameterType(pair.First.ParameterType, TypeName.Parse(patch.ExternTypes[pair.Second.TypeId])))).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Unknown or ambiguous generated fix binding: " + fix.Method.Name);
            actual.Add(matches[0].FullName);
        }
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(report.Bindings.Select(binding => binding.Target).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Generated fix list differs from the build bindings.");
        if (report.HasTypeGraph && !patch.NewClasses.Select(name => name.Split(',')[0]).Order(StringComparer.Ordinal).SequenceEqual(report.NewTypes.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Generated class inventory differs from the build type graph.");
    }

    private static bool MatchesParameterType(TypeReference actual, TypeName expected)
    {
        if (expected.IsArray)
            return actual is ArrayType array && array.IsVector == expected.IsSZArray
                && array.Rank == expected.GetArrayRank()
                && MatchesParameterType(array.ElementType, expected.GetElementType());
        if (expected.IsByRef)
            return actual is ByReferenceType reference && MatchesParameterType(reference.ElementType, expected.GetElementType());
        if (expected.IsPointer)
            return actual is PointerType pointer && MatchesParameterType(pointer.ElementType, expected.GetElementType());
        if (expected.IsConstructedGenericType)
        {
            if (actual is not GenericInstanceType instance || !MatchesParameterType(instance.ElementType, expected.GetGenericTypeDefinition()))
                return false;
            var arguments = expected.GetGenericArguments();
            return instance.GenericArguments.Count == arguments.Length
                && instance.GenericArguments.Zip(arguments).All(pair => MatchesParameterType(pair.First, pair.Second));
        }
        if (actual is TypeSpecification || actual.FullName.Replace('/', '+') != expected.FullName)
            return false;
        var assemblyName = actual.Scope switch
        {
            AssemblyNameReference assembly => assembly.Name,
            ModuleDefinition module => module.Assembly.Name.Name,
            _ => null,
        };
        return expected.AssemblyName is null || expected.AssemblyName.Name == assemblyName;
    }
}
