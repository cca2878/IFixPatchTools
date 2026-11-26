using System.Diagnostics;
using IFixPatch.Core;

namespace IFixPatch.Build;

public sealed class AdapterBuildOptions
{
    public string? ProjectPath { get; set; }
    public string? InjectFixRoot { get; set; }
}

public sealed record AdapterBuildResult(string AssemblyPath, string LogPath, string Log);

public sealed class GenerateOptions
{
    public string? InjectFixPath { get; set; }
    public string? InjectFixRoot { get; set; }
    public string? AdapterProjectPath { get; set; }
}

public sealed record GenerateResult(
    string PatchPath,
    string GenerationReportPath,
    string InjectFixLogPath,
    GenerationReport Report);

/// <summary>
/// Builds the version-matched InjectFix CLI adapter and invokes it to emit verified patch.bytes.
/// </summary>
public static class PatchGenerator
{
    public static string DefaultAdapterProjectPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && current is not null; depth++, current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "tools", "InjectFix.Cli", "InjectFix.Cli.csproj");
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "tools", "InjectFix.Cli", "InjectFix.Cli.csproj"));
    }

    public static async Task<AdapterBuildResult> BuildAdapterAsync(
        PreparedProfile prepared,
        string outputDirectory,
        AdapterBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new AdapterBuildOptions();
        BuildPipeline.ValidatePrepared(prepared);
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);

        var projectPath = options.ProjectPath is null
            ? DefaultAdapterProjectPath()
            : Path.GetFullPath(options.ProjectPath);
        if (!File.Exists(projectPath))
            throw new FileNotFoundException(
                "InjectFix adapter project was not found. Pass --project when running a relocated/published CLI.",
                projectPath);

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add("Release");
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(outputDirectory);
        start.ArgumentList.Add($"-p:GameIFixCoreSource={prepared.AdapterCoreSourcePath}");
        if (options.InjectFixRoot is not null)
            start.ArgumentList.Add($"-p:InjectFixRoot={Path.GetFullPath(options.InjectFixRoot)}");

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start adapter build.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var log = stdout + (stderr.Length == 0 ? "" : Environment.NewLine + stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"InjectFix adapter build failed with exit code {process.ExitCode}.\n{log}");

        var assembly = Path.Combine(outputDirectory, "IFix.dll");
        if (!File.Exists(assembly))
            throw new InvalidOperationException("Adapter build succeeded without producing IFix.dll.\n" + log);

        var logPath = Path.Combine(outputDirectory, "adapter-build.log");
        File.WriteAllText(logPath, log);
        return new AdapterBuildResult(assembly, logPath, log);
    }

    public static async Task<GenerateResult> GenerateAsync(
        string preparedProfilePath,
        string buildReportPath,
        string outputPatchPath,
        GenerateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new GenerateOptions();
        preparedProfilePath = Path.GetFullPath(preparedProfilePath);
        buildReportPath = Path.GetFullPath(buildReportPath);
        var output = Path.GetFullPath(outputPatchPath);

        var prepared = SourceBuilderJson.Load<PreparedProfile>(preparedProfilePath);
        var report = SourceBuilderJson.Load<BuildReport>(buildReportPath);
        BuildPipeline.ValidatePrepared(prepared);
        ValidateBuildReport(report, preparedProfilePath);
        if (options.InjectFixPath is not null && options.InjectFixRoot is not null)
            throw new ArgumentException("--injectfix and --injectfix-root are mutually exclusive.");

        var injectFix = options.InjectFixPath is null ? null : Path.GetFullPath(options.InjectFixPath);
        if (injectFix is null)
        {
            var adapterDirectory = Path.Combine(Path.GetDirectoryName(output)!, ".injectfix-adapter");
            var adapter = await BuildAdapterAsync(
                prepared,
                adapterDirectory,
                new AdapterBuildOptions
                {
                    ProjectPath = options.AdapterProjectPath,
                    InjectFixRoot = options.InjectFixRoot,
                },
                cancellationToken);
            injectFix = adapter.AssemblyPath;
            File.WriteAllText(output + ".adapter-build.log", adapter.Log);
        }

        var temporaryOutput = output + ".tmp." + Guid.NewGuid().ToString("N");
        string log;
        GenerationReport generationReport;
        var generationPath = output + ".generation.json";
        try
        {
            log = await RunInjectFixAsync(prepared, report, injectFix, temporaryOutput, cancellationToken);
            if (!File.Exists(temporaryOutput))
                throw new InvalidOperationException("InjectFix exited without producing a patch.");
            using var metadata = TargetResolver.CreateMetadata(prepared);
            var patch = PatchReader.ReadFile(temporaryOutput, metadata);
            PatchValidation.RequireValid(patch, metadata.TryGetOpCodeMap());
            InjectionLayout.Load(prepared).ValidatePatchIdentity(patch);
            BuildPatchVerifier.ValidateBindings(patch, report, metadata, prepared.TargetAssemblyIdentity);
            File.Move(temporaryOutput, output, true);
            generationReport = new GenerationReport
            {
                PatchSha256 = PathAndHash.Sha256(output),
                BuildReportSha256 = PathAndHash.Sha256(buildReportPath),
                Methods = patch.Methods.Count,
                InternalMethods = patch.Methods.Count - patch.FixList.Count,
            };
            SourceBuilderJson.Save(generationPath, generationReport);
        }
        finally
        {
            if (File.Exists(temporaryOutput))
                File.Delete(temporaryOutput);
        }
        var logPath = output + ".injectfix.log";
        File.WriteAllText(logPath, log);
        return new GenerateResult(output, generationPath, logPath, generationReport);
    }

    private static async Task<string> RunInjectFixAsync(
        PreparedProfile prepared,
        BuildReport report,
        string injectFixPath,
        string outputPath,
        CancellationToken cancellationToken)
    {
        injectFixPath = Path.GetFullPath(injectFixPath);
        outputPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (!File.Exists(injectFixPath))
            throw new FileNotFoundException("InjectFix CLI does not exist.", injectFixPath);

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(injectFixPath);
        start.ArgumentList.Add("-patch");
        start.ArgumentList.Add(prepared.IFixCoreAssemblyPath);
        start.ArgumentList.Add(report.GraftedAssembly);
        start.ArgumentList.Add("null");
        start.ArgumentList.Add(report.ProcessConfig);
        start.ArgumentList.Add(outputPath);
        foreach (var directory in prepared.ReferenceDirectories)
            start.ArgumentList.Add(directory);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start InjectFix CLI.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var log = stdout + (stderr.Length == 0 ? "" : Environment.NewLine + stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"InjectFix failed with exit code {process.ExitCode}.\n{log}");
        if (HasReportedError(stdout) || HasReportedError(stderr))
            throw new InvalidOperationException("InjectFix reported an error.\n" + log);
        return log;
    }

    private static bool HasReportedError(string text) =>
        text.Contains("Unhandled Exception", StringComparison.Ordinal) ||
        text.Contains("Error:", StringComparison.Ordinal);

    private static void ValidateBuildReport(BuildReport report, string preparedProfilePath)
    {
        preparedProfilePath = Path.GetFullPath(preparedProfilePath);
        if (Path.GetFullPath(report.PreparedProfile) != preparedProfilePath)
            throw new InvalidDataException("Build report belongs to a different prepared profile.");
        var inputs = new[]
        {
            (report.PreparedProfile, report.PreparedProfileSha256, "Prepared profile"),
            (report.Manifest, report.ManifestSha256, "Patch manifest"),
            (report.ImplementationAssembly, report.ImplementationAssemblySha256, "Implementation assembly"),
            (report.GraftedAssembly, report.GraftedAssemblySha256, "Grafted assembly"),
            (report.ProcessConfig, report.ProcessConfigSha256, "Process config"),
        };
        foreach (var (path, expectedHash, label) in inputs)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException(label + " no longer exists.", path);
            if (PathAndHash.Sha256(path) != expectedHash)
                throw new InvalidDataException(label + " hash drifted after build.");
        }

        var failed = report.Diagnostics.Where(diagnostic => diagnostic.Severity == "fail").ToList();
        if (failed.Count != 0)
        {
            var onlyVm = failed.All(diagnostic => diagnostic.Rule.StartsWith("vm-", StringComparison.Ordinal));
            var kind = onlyVm ? "failed VM check(s)" : "failed size check(s)";
            throw new InvalidDataException(
                $"Build report has {failed.Count} {kind}; re-run build and fix them first. " +
                "First: " + failed[0].Message);
        }

        if (report.Sources.Count == 0)
            throw new InvalidDataException(
                "Build report records no patch sources; regenerate it with a current build.");
        foreach (var source in report.Sources)
        {
            if (!File.Exists(source.Path))
                throw new FileNotFoundException("Patch source no longer exists.", source.Path);
            if (PathAndHash.Sha256(source.Path) != source.Sha256)
                throw new InvalidDataException(
                    $"Patch source changed after build: {source.Path}. Re-run compile before generate.");
        }
    }
}
