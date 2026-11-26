using System.Text.Json;
using IFixPatch.Core;

namespace IFixPatch.Build;

public sealed class PackOptions
{
    public string TargetPath { get; set; } = "";
    public string ManifestPath { get; set; } = "";
    public string OutputPatchPath { get; set; } = "";
    public string? WorkDirectory { get; set; }
    public string? InjectFixPath { get; set; }
    public string? InjectFixRoot { get; set; }
    public string? AdapterProjectPath { get; set; }
    public IReadOnlyList<string> ExtraMetadataDirectories { get; set; } = [];
    public TargetResolveOptions? TargetOptions { get; set; }
    public ProjectBuildOptions? ProjectOptions { get; set; }
}

public sealed class PackResult
{
    public string PreparedProfilePath { get; set; } = "";
    public bool PreparedFromCache { get; set; }
    public string AdapterPath { get; set; } = "";
    public bool AdapterFromCache { get; set; }
    public string BuildReportPath { get; set; } = "";
    public BuildReport BuildReport { get; set; } = new();
    public string? PatchPath { get; set; }
    public string? VerificationReportPath { get; set; }
    public PatchVerificationReport? VerificationReport { get; set; }
    public string? ProvenancePath { get; set; }
    public bool BuildFailed => BuildReport.Diagnostics.Any(d => d.Severity == "fail");
    public bool Succeeded => !BuildFailed && VerificationReport is { IsValid: true };
}

/// <summary>
/// Incremental end-to-end source-to-patch pipeline: prepare (cached) -> adapter (cached) ->
/// compile/graft -> generate -> verify -> provenance.
/// </summary>
public static class PatchPacker
{
    private sealed class AdapterFingerprint
    {
        public string AdapterCoreSourceSha256 { get; set; } = "";
        public string ProjectPath { get; set; } = "";
        public string InjectFixRoot { get; set; } = "";
        public string AssemblySha256 { get; set; } = "";
    }

    public static async Task<PackResult> PackAsync(PackOptions options, CancellationToken cancellationToken = default)
    {
        if (options.InjectFixPath is not null && options.InjectFixRoot is not null)
            throw new ArgumentException("--injectfix and --injectfix-root are mutually exclusive.");

        var targetPath = Path.GetFullPath(options.TargetPath);
        var manifestPath = Path.GetFullPath(options.ManifestPath);
        var outputPatchPath = Path.GetFullPath(options.OutputPatchPath);
        var work = options.WorkDirectory is not null
            ? Path.GetFullPath(options.WorkDirectory)
            : Path.Combine(Path.GetDirectoryName(outputPatchPath)!, ".pack-work");
        Directory.CreateDirectory(work);

        // 1. Prepare (content-addressed incremental cache inside work directory)
        var targetOpts = new TargetResolveOptions
        {
            AssemblyName = options.TargetOptions?.AssemblyName,
            KnownPatchPath = options.TargetOptions?.KnownPatchPath,
            TargetFramework = options.TargetOptions?.TargetFramework,
            CacheDirectory = options.TargetOptions?.CacheDirectory ?? work,
        };
        var resolvedTarget = TargetResolver.ResolvePrepared(targetPath, targetOpts);
        var prepared = resolvedTarget.Prepared;
        var preparedPath = resolvedTarget.PreparedProfilePath;

        // 2. Adapter (incremental cache unless --injectfix supplied)
        string effectiveInjectFix;
        bool adapterFromCache;
        if (options.InjectFixPath is not null)
        {
            effectiveInjectFix = Path.GetFullPath(options.InjectFixPath);
            adapterFromCache = true;
        }
        else
        {
            var adapterDir = Path.Combine(work, "adapter");
            var resolvedProject = options.AdapterProjectPath is not null
                ? Path.GetFullPath(options.AdapterProjectPath)
                : PatchGenerator.DefaultAdapterProjectPath();
            var resolvedRoot = options.InjectFixRoot is not null ? Path.GetFullPath(options.InjectFixRoot) : "";
            var adapterAssembly = Path.Combine(adapterDir, "IFix.dll");
            var fingerprintPath = Path.Combine(adapterDir, "adapter-fingerprint.json");

            if (TryReuseAdapter(prepared, adapterAssembly, fingerprintPath, resolvedProject, resolvedRoot))
            {
                effectiveInjectFix = adapterAssembly;
                adapterFromCache = true;
            }
            else
            {
                var adapter = await PatchGenerator.BuildAdapterAsync(
                    prepared,
                    adapterDir,
                    new AdapterBuildOptions { ProjectPath = resolvedProject, InjectFixRoot = options.InjectFixRoot },
                    cancellationToken);
                BuildJson.Save(fingerprintPath, new AdapterFingerprint
                {
                    AdapterCoreSourceSha256 = prepared.AdapterCoreSourceSha256,
                    ProjectPath = resolvedProject,
                    InjectFixRoot = resolvedRoot,
                    AssemblySha256 = PathAndHash.Sha256(adapter.AssemblyPath),
                });
                effectiveInjectFix = adapter.AssemblyPath;
                adapterFromCache = false;
            }
        }

        // 3. Compile & graft
        var buildDir = Path.Combine(work, "build");
        var buildReport = new BuildPipeline().Build(preparedPath, manifestPath, buildDir, options.ProjectOptions);
        var buildReportPath = Path.Combine(buildDir, "build-report.json");
        if (buildReport.Diagnostics.Any(d => d.Severity == "fail"))
        {
            return new PackResult
            {
                PreparedProfilePath = preparedPath,
                PreparedFromCache = resolvedTarget.FromCache,
                AdapterPath = effectiveInjectFix,
                AdapterFromCache = adapterFromCache,
                BuildReportPath = buildReportPath,
                BuildReport = buildReport,
            };
        }

        // 4. Generate
        await PatchGenerator.GenerateAsync(
            preparedPath,
            buildReportPath,
            outputPatchPath,
            new GenerateOptions { InjectFixPath = effectiveInjectFix },
            cancellationToken);

        // 5. Verify
        var verifyReport = BuildPatchVerifier.Verify(prepared, outputPatchPath, new BuildPatchVerifyOptions
        {
            BuildReportPath = buildReportPath,
            ExtraMetadataDirectories = options.ExtraMetadataDirectories,
        });
        var verifyPath = outputPatchPath + ".verify.json";
        Directory.CreateDirectory(Path.GetDirectoryName(verifyPath)!);
        File.WriteAllText(verifyPath, JsonSerializer.Serialize(verifyReport, BuildJson.Options));

        // 6. Re-verify source integrity against mid-build modification & emit provenance summary
        var driftedSources = buildReport.Sources
            .Where(s => !File.Exists(s.Path) || PathAndHash.Sha256(s.Path) != s.Sha256)
            .Select(s => s.Path)
            .ToList();
        if (driftedSources.Count != 0)
            throw new InvalidDataException("Patch source changed during pack: " + string.Join(", ", driftedSources));

        var provenancePath = outputPatchPath + ".provenance.json";
        BuildJson.Save(provenancePath, new
        {
            target = targetPath,
            targetSha256 = File.Exists(targetPath) ? PathAndHash.Sha256(targetPath) : null,
            manifest = manifestPath,
            manifestSha256 = buildReport.ManifestSha256,
            preparedProfile = preparedPath,
            preparedProfileSha256 = buildReport.PreparedProfileSha256,
            buildReport = buildReportPath,
            buildReportSha256 = PathAndHash.Sha256(buildReportPath),
            patch = outputPatchPath,
            patchSha256 = PathAndHash.Sha256(outputPatchPath),
            patchBytes = new FileInfo(outputPatchPath).Length,
            verified = verifyReport.IsValid,
            bindings = buildReport.Bindings.Select(b => new { b.Target, b.NativeSlot }).ToArray(),
            sources = buildReport.Sources,
        });

        return new PackResult
        {
            PreparedProfilePath = preparedPath,
            PreparedFromCache = resolvedTarget.FromCache,
            AdapterPath = effectiveInjectFix,
            AdapterFromCache = adapterFromCache,
            BuildReportPath = buildReportPath,
            BuildReport = buildReport,
            PatchPath = outputPatchPath,
            VerificationReportPath = verifyPath,
            VerificationReport = verifyReport,
            ProvenancePath = provenancePath,
        };
    }

    private static bool TryReuseAdapter(
        PreparedProfile prepared,
        string adapterAssembly,
        string fingerprintPath,
        string projectPath,
        string injectFixRoot)
    {
        if (!File.Exists(adapterAssembly) || !File.Exists(fingerprintPath)) return false;
        try
        {
            var fingerprint = BuildJson.Load<AdapterFingerprint>(fingerprintPath);
            return fingerprint.AdapterCoreSourceSha256 == prepared.AdapterCoreSourceSha256 &&
                   fingerprint.ProjectPath == projectPath &&
                   fingerprint.InjectFixRoot == injectFixRoot &&
                   fingerprint.AssemblySha256 == PathAndHash.Sha256(adapterAssembly);
        }
        catch
        {
            return false;
        }
    }
}
