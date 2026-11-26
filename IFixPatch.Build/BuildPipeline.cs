namespace IFixPatch.Build;

public sealed class BuildPipeline
{
    public BuildReport Build(string preparedProfilePath, string manifestOrProjectPath, string outputDirectory) =>
        Build(preparedProfilePath, manifestOrProjectPath, outputDirectory, projectOptions: null);

    public BuildReport Build(
        string preparedProfilePath,
        string manifestOrProjectPath,
        string outputDirectory,
        ProjectBuildOptions? projectOptions)
    {
        if (manifestOrProjectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return BuildProject(preparedProfilePath, manifestOrProjectPath, outputDirectory, projectOptions);
        if (projectOptions is { Properties.Count: > 0 })
            throw new InvalidDataException("MSBuild properties (-p/--property) are only supported when building a .csproj project.");

        preparedProfilePath = Path.GetFullPath(preparedProfilePath);
        manifestOrProjectPath = Path.GetFullPath(manifestOrProjectPath);
        outputDirectory = Path.GetFullPath(outputDirectory);
        var prepared = BuildJson.Load<PreparedProfile>(preparedProfilePath);
        var manifest = PathAndHash.LoadResolvedManifest(manifestOrProjectPath);
        PathAndHash.RequireAssemblyFileName(manifest.AssemblyName, "Implementation assembly name");
        ValidatePrepared(prepared);
        if (StringComparer.OrdinalIgnoreCase.Equals(manifest.AssemblyName, prepared.TargetAssemblyName))
            throw new InvalidDataException("Implementation assembly name must differ from the target assembly name.");

        Directory.CreateDirectory(outputDirectory);
        var implementationPath = Path.Combine(outputDirectory, manifest.AssemblyName + ".dll");
        var graftedPath = Path.Combine(outputDirectory, prepared.TargetAssemblyName + ".grafted.dll");
        var processConfigPath = Path.Combine(outputDirectory, "process_cfg");

        new SourceCompiler().Compile(prepared, manifest, implementationPath);
        var grafter = new BodyGrafter();
        var bindings = grafter.Graft(
            prepared, manifest, implementationPath, graftedPath, processConfigPath);

        var report = new BuildReport
        {
            PreparedProfile = preparedProfilePath,
            PreparedProfileSha256 = PathAndHash.Sha256(preparedProfilePath),
            Manifest = manifestOrProjectPath,
            ManifestSha256 = PathAndHash.Sha256(manifestOrProjectPath),
            Sources = [.. manifest.Sources.Select(source => new SourceFileRecord
            {
                Path = source,
                Sha256 = PathAndHash.Sha256(source),
            })],
            ImplementationAssembly = implementationPath,
            ImplementationAssemblySha256 = PathAndHash.Sha256(implementationPath),
            GraftedAssembly = graftedPath,
            GraftedAssemblySha256 = PathAndHash.Sha256(graftedPath),
            ProcessConfig = processConfigPath,
            ProcessConfigSha256 = PathAndHash.Sha256(processConfigPath),
            Bindings = bindings,
            HasTypeGraph = grafter.HasTypeGraph,
            NewTypes = grafter.NewTypes,
            AddedFields = grafter.AddedFields,
            AddedProperties = grafter.AddedProperties,
            Helpers = [.. grafter.Helpers],
            GenericInstances = [.. grafter.GenericInstances],
            Size = grafter.Size,
            Diagnostics = [.. grafter.Diagnostics],
        };
        BuildJson.Save(Path.Combine(outputDirectory, "build-report.json"), report);
        return report;
    }

    public BuildReport BuildProject(
        string preparedProfilePath,
        string projectPath,
        string outputDirectory,
        ProjectBuildOptions? options = null)
    {
        preparedProfilePath = Path.GetFullPath(preparedProfilePath);
        projectPath = Path.GetFullPath(projectPath);
        outputDirectory = Path.GetFullPath(outputDirectory);
        var prepared = BuildJson.Load<PreparedProfile>(preparedProfilePath);
        ValidatePrepared(prepared);

        Directory.CreateDirectory(outputDirectory);
        var compiled = new ProjectCompiler().Compile(prepared, preparedProfilePath, projectPath, outputDirectory, options);
        if (StringComparer.OrdinalIgnoreCase.Equals(compiled.AssemblyName, prepared.TargetAssemblyName))
            throw new InvalidDataException("Implementation assembly name must differ from the target assembly name.");

        var graftedPath = Path.Combine(outputDirectory, prepared.TargetAssemblyName + ".grafted.dll");
        var processConfigPath = Path.Combine(outputDirectory, "process_cfg");
        var manifest = new PatchManifest
        {
            Name = compiled.AssemblyName,
            AssemblyName = compiled.AssemblyName,
            Limits = compiled.Limits,
        };

        var grafter = new BodyGrafter();
        var bindings = grafter.Graft(
            prepared,
            manifest,
            compiled.PrimaryAssemblyPath,
            compiled.CompanionAssemblyPaths,
            graftedPath,
            processConfigPath);

        var report = new BuildReport
        {
            PreparedProfile = preparedProfilePath,
            PreparedProfileSha256 = PathAndHash.Sha256(preparedProfilePath),
            Manifest = projectPath,
            ManifestSha256 = PathAndHash.Sha256(projectPath),
            Sources = [.. compiled.SourceFiles.Select(source => new SourceFileRecord
            {
                Path = source,
                Sha256 = PathAndHash.Sha256(source),
            })],
            ImplementationAssembly = compiled.PrimaryAssemblyPath,
            ImplementationAssemblySha256 = PathAndHash.Sha256(compiled.PrimaryAssemblyPath),
            CompanionAssemblies = compiled.CompanionAssemblyPaths.Count > 0 ? [.. compiled.CompanionAssemblyPaths] : null,
            GraftedAssembly = graftedPath,
            GraftedAssemblySha256 = PathAndHash.Sha256(graftedPath),
            ProcessConfig = processConfigPath,
            ProcessConfigSha256 = PathAndHash.Sha256(processConfigPath),
            Bindings = bindings,
            HasTypeGraph = grafter.HasTypeGraph,
            NewTypes = grafter.NewTypes,
            AddedFields = grafter.AddedFields,
            AddedProperties = grafter.AddedProperties,
            Helpers = [.. grafter.Helpers],
            GenericInstances = [.. grafter.GenericInstances],
            Size = grafter.Size,
            Diagnostics = [.. grafter.Diagnostics],
        };
        BuildJson.Save(Path.Combine(outputDirectory, "build-report.json"), report);
        return report;
    }

    public static void ValidatePrepared(PreparedProfile prepared)
    {
        if (string.IsNullOrWhiteSpace(prepared.TargetAssemblyName) || string.IsNullOrWhiteSpace(prepared.TargetAssemblyIdentity))
            throw new InvalidDataException("Prepared profile has no target assembly identity; run prepare again.");
        if (string.IsNullOrWhiteSpace(prepared.InjectionLayoutPath) || string.IsNullOrWhiteSpace(prepared.InjectionLayoutSha256))
            throw new InvalidDataException("Prepared profile has no injection layout; run prepare again.");
        var inputs = new[]
        {
            prepared.SourceAssemblyPath,
            prepared.IFixCoreAssemblyPath,
            prepared.AdapterCoreSourcePath,
            prepared.CatalogPath,
            prepared.FieldCatalogPath,
            prepared.CleanAssemblyPath,
            prepared.CompileReferenceAssemblyPath,
            prepared.InjectionLayoutPath,
        };
        foreach (var input in inputs)
            if (!File.Exists(input))
                throw new FileNotFoundException("Prepared profile input no longer exists.", input);

        if (PathAndHash.Sha256(prepared.SourceAssemblyPath) != prepared.SourceAssemblySha256)
            throw new InvalidDataException("Source target assembly hash drifted after prepare.");
        foreach (var assembly in new[] { prepared.SourceAssemblyPath, prepared.CleanAssemblyPath, prepared.CompileReferenceAssemblyPath })
        {
            var identity = System.Reflection.AssemblyName.GetAssemblyName(assembly);
            if (identity.Name != prepared.TargetAssemblyName || identity.FullName != prepared.TargetAssemblyIdentity)
                throw new InvalidDataException("Prepared assembly identity mismatch: " + assembly);
        }
        if (PathAndHash.Sha256(prepared.InjectionLayoutPath) != prepared.InjectionLayoutSha256)
            throw new InvalidDataException("Injection layout hash drifted after prepare.");
        var layout = InjectionLayout.Load(prepared);
        if (System.Reflection.AssemblyName.GetAssemblyName(prepared.IFixCoreAssemblyPath).FullName != layout.RuntimeAssemblyIdentity)
            throw new InvalidDataException("Injection layout runtime identity differs from IFix.Core.");
        if (PathAndHash.Sha256(prepared.IFixCoreAssemblyPath) != prepared.IFixCoreAssemblySha256)
            throw new InvalidDataException("IFix.Core hash drifted after prepare.");
        if (PathAndHash.Sha256(prepared.AdapterCoreSourcePath) != prepared.AdapterCoreSourceSha256)
            throw new InvalidDataException("Adapter IFix.Core source drifted after prepare.");
        if (PathAndHash.Sha256(prepared.CatalogPath) != prepared.CatalogSha256)
            throw new InvalidDataException("Assembly catalog hash drifted after prepare.");
        if (PathAndHash.Sha256(prepared.FieldCatalogPath) != prepared.FieldCatalogSha256)
            throw new InvalidDataException("Field catalog hash drifted after prepare.");
        if (PathAndHash.Sha256(prepared.CleanAssemblyPath) != prepared.CleanAssemblySha256)
            throw new InvalidDataException("Clean shell hash drifted after prepare.");
        if (PathAndHash.Sha256(prepared.CompileReferenceAssemblyPath) != prepared.CompileReferenceAssemblySha256)
            throw new InvalidDataException("Compile reference hash drifted after prepare.");
        if (prepared.KnownPatchPath is not null &&
            PathAndHash.Sha256(prepared.KnownPatchPath) != prepared.KnownPatchSha256)
            throw new InvalidDataException("Known patch hash drifted after prepare.");
    }
}
