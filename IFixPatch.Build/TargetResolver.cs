using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IFixPatch.Core;
using Mono.Cecil;

namespace IFixPatch.Build;

public sealed class TargetResolveOptions
{
    public string? AssemblyName { get; set; }
    public string? KnownPatchPath { get; set; }
    public string? CacheDirectory { get; set; }
    public string? TargetFramework { get; set; }
}

public sealed record ResolvedTarget(PreparedProfile Prepared, string PreparedProfilePath, bool FromCache);

/// <summary>
/// Resolves a target input — a DummyDll directory, a target/profile JSON file, or an already
/// prepared prepared-profile.json — using tool-agnostic type discovery and content-addressed caching.
/// </summary>
public static class TargetResolver
{
    /// <summary>
    /// Discovers IFix runtime and injected target assemblies directly from a DummyDll directory
    /// by scanning ECMA-335 type definitions (no dumper-specific filenames or tool fingerprints).
    /// </summary>
    public static SourceBuilderProfile DiscoverFromDirectory(string dummyDllDirectory, TargetResolveOptions? options = null)
    {
        options ??= new TargetResolveOptions();
        var dir = Path.GetFullPath(dummyDllDirectory);
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"DummyDll directory does not exist: {dir}");

        var dlls = Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFullPath)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (dlls.Count == 0)
            throw new InvalidDataException($"No .dll assemblies found in DummyDll directory: {dir}");

        var runtimeCandidates = new List<(string Path, string Name)>();
        var targetCandidates = new List<(string Path, string Name)>();

        foreach (var dll in dlls)
        {
            try
            {
                using var assembly = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
                var module = assembly.MainModule;
                var asmName = assembly.Name.Name;

                var hasCode = module.GetType("IFix.Core.Code") is not null;
                var hasInstruction = module.GetType("IFix.Core.Instruction") is not null;
                if (hasCode && hasInstruction)
                    runtimeCandidates.Add((dll, asmName));

                var hasWrapper = module.GetType("IFix.ILFixDynamicMethodWrapper") is not null;
                var hasIdMap = module.Types.Any(t => t.Namespace == "IFix" && t.Name.StartsWith("IDMAP", StringComparison.Ordinal));
                if (hasWrapper || hasIdMap)
                    targetCandidates.Add((dll, asmName));
            }
            catch
            {
                // Ignore non-CLI native DLLs or unreadable auxiliary binaries in the directory.
            }
        }

        if (runtimeCandidates.Count == 0)
            throw new InvalidDataException(
                $"No IFix runtime assembly (containing IFix.Core.Code and IFix.Core.Instruction) was found in {dir}.");
        if (runtimeCandidates.Count > 1)
            throw new InvalidDataException(
                $"Multiple IFix runtime assemblies found in {dir}: {string.Join(", ", runtimeCandidates.Select(c => c.Name))}.");

        if (targetCandidates.Count == 0)
            throw new InvalidDataException(
                $"No InjectFix-injected target assembly (containing IFix.ILFixDynamicMethodWrapper or IFix.IDMAP*) was found in {dir}.");

        (string Path, string Name) selectedTarget;
        if (!string.IsNullOrWhiteSpace(options.AssemblyName))
        {
            var wanted = options.AssemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? options.AssemblyName[..^4]
                : options.AssemblyName;
            var matches = targetCandidates
                .Where(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
                throw new InvalidDataException(
                    $"Requested target assembly '{options.AssemblyName}' was not found among injected assemblies in {dir}: " +
                    string.Join(", ", targetCandidates.Select(c => c.Name)));
            selectedTarget = matches[0];
        }
        else if (targetCandidates.Count == 1)
        {
            selectedTarget = targetCandidates[0];
        }
        else
        {
            throw new InvalidDataException(
                $"Multiple InjectFix-injected target assemblies found in {dir}: {string.Join(", ", targetCandidates.Select(c => c.Name))}. " +
                "Specify --assembly <name> to select one.");
        }

        var folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new SourceBuilderProfile
        {
            Name = string.IsNullOrWhiteSpace(folderName) ? selectedTarget.Name : folderName,
            TargetFramework = string.IsNullOrWhiteSpace(options.TargetFramework) ? "net471" : options.TargetFramework,
            DummyDllDirectory = dir,
            AssemblyName = selectedTarget.Name,
            AssemblyPath = selectedTarget.Path,
            IFixCoreAssemblyPath = runtimeCandidates[0].Path,
            KnownPatchPath = options.KnownPatchPath is null ? null : Path.GetFullPath(options.KnownPatchPath),
            ReferenceDirectories = [dir],
        };
    }

    /// <summary>Loads a resolved profile from either a DummyDll directory or a target/profile JSON file.</summary>
    public static SourceBuilderProfile LoadProfile(string targetPath, TargetResolveOptions? options = null)
    {
        options ??= new TargetResolveOptions();
        var full = Path.GetFullPath(targetPath);
        if (Directory.Exists(full))
            return DiscoverFromDirectory(full, options);
        if (!File.Exists(full))
            throw new FileNotFoundException("Target path does not exist.", full);
        if (IsPreparedProfileFile(full))
            throw new InvalidDataException($"'{full}' is already a prepared-profile.json; pass the source DummyDll directory or target/profile JSON.");

        var profile = PathAndHash.LoadResolvedProfile(full);
        if (!string.IsNullOrWhiteSpace(options.KnownPatchPath))
            profile.KnownPatchPath = Path.GetFullPath(options.KnownPatchPath);
        if (!string.IsNullOrWhiteSpace(options.TargetFramework))
            profile.TargetFramework = options.TargetFramework;
        if (!string.IsNullOrWhiteSpace(options.AssemblyName) && !string.IsNullOrWhiteSpace(profile.DummyDllDirectory))
        {
            var rediscovered = DiscoverFromDirectory(profile.DummyDllDirectory, new TargetResolveOptions
            {
                AssemblyName = options.AssemblyName,
                KnownPatchPath = profile.KnownPatchPath,
                TargetFramework = profile.TargetFramework,
            });
            profile.AssemblyPath = rediscovered.AssemblyPath;
            profile.IFixCoreAssemblyPath = rediscovered.IFixCoreAssemblyPath;
        }
        return profile;
    }

    /// <summary>
    /// Resolves any target input (DummyDll directory, target/profile JSON, or prepared-profile.json)
    /// into a validated PreparedProfile, automatically caching preparation outputs by content hash.
    /// </summary>
    public static ResolvedTarget ResolvePrepared(string targetPath, TargetResolveOptions? options = null)
    {
        options ??= new TargetResolveOptions();
        var full = Path.GetFullPath(targetPath);

        if (File.Exists(full) && IsPreparedProfileFile(full))
        {
            var existing = SourceBuilderJson.Load<PreparedProfile>(full);
            BuildPipeline.ValidatePrepared(existing);
            return new ResolvedTarget(existing, full, FromCache: true);
        }

        var profile = LoadProfile(full, options);
        var sourceLabel = Directory.Exists(full) ? full : full;
        var cacheKey = ComputeCacheKey(profile);
        var cacheRoot = !string.IsNullOrWhiteSpace(options.CacheDirectory)
            ? Path.GetFullPath(options.CacheDirectory)
            : DefaultCacheRoot(full);
        var preparedDir = Path.Combine(cacheRoot, "prepared-" + cacheKey);
        var preparedPath = Path.Combine(preparedDir, "prepared-profile.json");

        if (TryReusePrepared(profile, sourceLabel, preparedPath, out var cached))
            return new ResolvedTarget(cached!, preparedPath, FromCache: true);

        var prepared = new AssemblyPreparer().Prepare(profile, sourceLabel, preparedDir);
        return new ResolvedTarget(prepared, preparedPath, FromCache: false);
    }

    /// <summary>
    /// Opens a DummyDllSource directly from a DummyDll directory, target/profile JSON, or prepared-profile.json.
    /// </summary>
    public static DummyDllSource OpenMetadata(string targetPath, TargetResolveOptions? options = null)
    {
        var full = Path.GetFullPath(targetPath);
        if (Directory.Exists(full))
            return new DummyDllSource(full);
        if (!File.Exists(full))
            throw new FileNotFoundException("Target path does not exist.", full);
        if (IsPreparedProfileFile(full))
        {
            var prepared = SourceBuilderJson.Load<PreparedProfile>(full);
            BuildPipeline.ValidatePrepared(prepared);
            return CreateMetadata(prepared);
        }

        var profile = LoadProfile(full, options);
        var dirs = profile.ReferenceDirectories
            .Prepend(Path.GetDirectoryName(profile.AssemblyPath)!)
            .Append(Path.GetDirectoryName(profile.IFixCoreAssemblyPath)!)
            .Distinct(StringComparer.Ordinal);
        var explicitAssemblies = new[] { profile.AssemblyPath, profile.IFixCoreAssemblyPath }
            .Distinct(StringComparer.Ordinal);
        return new DummyDllSource(dirs, explicitAssemblies);
    }

    public static DummyDllSource CreateMetadata(PreparedProfile prepared) => new(
        prepared.ReferenceDirectories
            .Prepend(Path.GetDirectoryName(prepared.SourceAssemblyPath)!)
            .Append(Path.GetDirectoryName(prepared.IFixCoreAssemblyPath)!)
            .Distinct(StringComparer.Ordinal),
        new[] { prepared.SourceAssemblyPath, prepared.IFixCoreAssemblyPath }.Distinct(StringComparer.Ordinal));

    public static bool IsPreparedProfileFile(string filePath)
    {
        if (!File.Exists(filePath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("cleanAssemblyPath", out _) &&
                   doc.RootElement.TryGetProperty("compileReferenceAssemblyPath", out _);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReusePrepared(
        SourceBuilderProfile sourceProfile,
        string sourcePath,
        string preparedPath,
        out PreparedProfile? cached)
    {
        cached = null;
        if (!File.Exists(preparedPath)) return false;
        try
        {
            var refs = sourceProfile.ReferenceDirectories.Count > 0
                ? sourceProfile.ReferenceDirectories
                : [Path.GetDirectoryName(sourceProfile.AssemblyPath)!];
            var prepared = SourceBuilderJson.Load<PreparedProfile>(preparedPath);
            if (Path.GetFullPath(prepared.SourceProfilePath) != Path.GetFullPath(sourcePath) ||
                Path.GetFullPath(prepared.SourceAssemblyPath) != Path.GetFullPath(sourceProfile.AssemblyPath) ||
                Path.GetFullPath(prepared.IFixCoreAssemblyPath) != Path.GetFullPath(sourceProfile.IFixCoreAssemblyPath) ||
                prepared.Name != sourceProfile.Name ||
                prepared.TargetFramework != sourceProfile.TargetFramework ||
                prepared.KnownPatchPath != sourceProfile.KnownPatchPath ||
                !prepared.ReferenceDirectories.SequenceEqual(refs, StringComparer.Ordinal))
                return false;

            BuildPipeline.ValidatePrepared(prepared);
            var layout = InjectionLayout.Load(prepared);
            if (layout.BridgeInterfaces is null || layout.DynamicWrappers is null)
                return false;

            cached = prepared;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string DefaultCacheRoot(string targetPath)
    {
        var baseDir = Directory.Exists(targetPath)
            ? targetPath
            : Path.GetDirectoryName(targetPath)!;
        return Path.Combine(baseDir, ".ifix-cache");
    }

    private static string ComputeCacheKey(SourceBuilderProfile profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine(profile.Name);
        sb.AppendLine(profile.TargetFramework);
        sb.AppendLine(Path.GetFullPath(profile.AssemblyPath));
        sb.AppendLine(PathAndHash.Sha256(profile.AssemblyPath));
        sb.AppendLine(Path.GetFullPath(profile.IFixCoreAssemblyPath));
        sb.AppendLine(PathAndHash.Sha256(profile.IFixCoreAssemblyPath));
        if (profile.KnownPatchPath is not null)
        {
            sb.AppendLine(Path.GetFullPath(profile.KnownPatchPath));
            sb.AppendLine(PathAndHash.Sha256(profile.KnownPatchPath));
        }
        foreach (var dir in profile.ReferenceDirectories)
            sb.AppendLine(Path.GetFullPath(dir));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }
}
