using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;

namespace IFixPatch.Build;

public sealed class ProjectBuildOptions
{
    public string Configuration { get; set; } = "Release";
    public Dictionary<string, string> Properties { get; set; } = new();
}

public sealed record ProjectCompileResult(
    string AssemblyName,
    string PrimaryAssemblyPath,
    IReadOnlyList<string> CompanionAssemblyPaths,
    IReadOnlyList<string> SourceFiles,
    PatchLimits Limits);

/// <summary>
/// Compiles a standard C# <c>.csproj</c> patch project (and any <c>&lt;ProjectReference&gt;</c>
/// component libraries) against a prepared target's <c>IFixTarget.props</c> via <c>dotnet build</c>.
/// </summary>
public sealed class ProjectCompiler
{
    public ProjectCompileResult Compile(
        PreparedProfile prepared,
        string preparedProfilePath,
        string projectPath,
        string outputDirectory,
        ProjectBuildOptions? options = null)
    {
        options ??= new ProjectBuildOptions();
        projectPath = Path.GetFullPath(projectPath);
        if (!File.Exists(projectPath))
            throw new FileNotFoundException("Patch project file does not exist.", projectPath);

        var targetPropsPath = TargetPropsWriter.Ensure(prepared, preparedProfilePath);
        var preparedDir = Path.GetDirectoryName(Path.GetFullPath(preparedProfilePath))!;
        var fullOutDir = Path.GetFullPath(outputDirectory);
        var projectBinDir = Path.Combine(fullOutDir, "project-bin");
        var compileInputsDir = Path.Combine(fullOutDir, "compile-inputs");
        if (Directory.Exists(projectBinDir))
            Directory.Delete(projectBinDir, recursive: true);
        if (Directory.Exists(compileInputsDir))
            Directory.Delete(compileInputsDir, recursive: true);
        Directory.CreateDirectory(projectBinDir);
        Directory.CreateDirectory(compileInputsDir);

        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h ? h : "dotnet";
        var start = new ProcessStartInfo
        {
            FileName = host,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add(options.Configuration);
        start.ArgumentList.Add("--output");
        start.ArgumentList.Add(projectBinDir);
        start.ArgumentList.Add("-nologo");
        start.ArgumentList.Add($"-p:IFixTargetProps={targetPropsPath}");
        start.ArgumentList.Add($"-p:IFixTargetDir={preparedDir}");
        start.ArgumentList.Add($"-p:IFixCompileManifestDir={compileInputsDir}");
        start.ArgumentList.Add("-p:UseAppHost=false");
        start.ArgumentList.Add("-t:Build");
        start.ArgumentList.Add("-getProperty:AssemblyName");
        start.ArgumentList.Add("-getProperty:IFixEvaluationStackLimit");
        start.ArgumentList.Add("-getProperty:IFixWarnEvaluationStackPercent");
        start.ArgumentList.Add("-getProperty:IFixFailEvaluationStackPercent");
        start.ArgumentList.Add("-getProperty:IFixWarnInstructionCount");
        start.ArgumentList.Add("-getProperty:IFixWarnHelperCount");
        foreach (var (key, value) in options.Properties.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidDataException("MSBuild property name cannot be empty.");
            start.ArgumentList.Add($"-p:{key}={EscapeMsBuildPropertyValue(value)}");
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start dotnet build.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(stdoutTask, stderrTask);
        var stdout = stdoutTask.Result;
        var stderr = stderrTask.Result;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"C# project build failed with exit code {process.ExitCode}.\n{stdout}\n{stderr}");

        var props = ParseGetPropertiesJson(stdout);
        var assemblyName = props.TryGetValue("AssemblyName", out var propName) && !string.IsNullOrWhiteSpace(propName)
            ? propName
            : Path.GetFileNameWithoutExtension(projectPath);
        PathAndHash.RequireAssemblyFileName(assemblyName, "Project assembly name");

        var primaryPath = Path.Combine(projectBinDir, assemblyName + ".dll");
        if (!File.Exists(primaryPath))
            throw new InvalidOperationException(
                $"Project build succeeded but did not produce expected assembly: {primaryPath}\n{stdout}");

        var excludedNames = SourceCompiler.CollectReferences(prepared, includeAnnotations: true)
            .Select(p => AssemblyName.GetAssemblyName(p).Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        excludedNames.Add(TargetPropsWriter.AnnotationsAssemblyName);
        excludedNames.Add(prepared.TargetAssemblyName);
        excludedNames.Add(assemblyName);

        var companions = Directory.EnumerateFiles(projectBinDir, "*.dll", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFullPath)
            .Where(IsManagedAssembly)
            .Where(dll =>
            {
                var name = AssemblyName.GetAssemblyName(dll).Name;
                return !string.IsNullOrWhiteSpace(name) && !excludedNames.Contains(name);
            })
            .Order(StringComparer.Ordinal)
            .ToList();

        var sources = CollectSourceFiles(projectPath, primaryPath, companions, compileInputsDir, prepared);
        var limits = ParseLimits(props);
        return new ProjectCompileResult(assemblyName, primaryPath, companions, sources, limits);
    }

    private static Dictionary<string, string> ParseGetPropertiesJson(string stdout)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var trimmed = stdout.Trim();
        var jsonStart = trimmed.IndexOf('{');
        var jsonEnd = trimmed.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
            return result;
        try
        {
            using var doc = JsonDocument.Parse(trimmed[jsonStart..(jsonEnd + 1)]);
            if (doc.RootElement.TryGetProperty("Properties", out var propsObj) && propsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in propsObj.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        result[prop.Name] = prop.Value.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
            // Fallback to project file name if MSBuild emitted non-JSON output.
        }
        return result;
    }

    private static PatchLimits ParseLimits(Dictionary<string, string> props)
    {
        var limits = new PatchLimits();
        if (TryInt(props, "IFixEvaluationStackLimit", out var stackLimit)) limits.EvaluationStackLimit = stackLimit;
        if (TryInt(props, "IFixWarnEvaluationStackPercent", out var warnPct)) limits.WarnEvaluationStackPercent = warnPct;
        if (TryInt(props, "IFixFailEvaluationStackPercent", out var failPct)) limits.FailEvaluationStackPercent = failPct;
        if (TryInt(props, "IFixWarnInstructionCount", out var warnInstr)) limits.WarnInstructionCount = warnInstr;
        if (TryInt(props, "IFixWarnHelperCount", out var warnHelper)) limits.WarnHelperCount = warnHelper;
        return limits;
    }

    private static bool TryInt(Dictionary<string, string> props, string key, out int value)
    {
        value = 0;
        return props.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out value);
    }

    private static List<string> CollectSourceFiles(
        string projectPath,
        string primaryAssemblyPath,
        IReadOnlyList<string> companionPaths,
        string compileInputsDir,
        PreparedProfile prepared)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var intermediateRoots = new List<string>();
        CollectProjectGraphFiles(projectPath, files);

        // 1. Primary source of truth: exact @(Compile) items recorded by _IFixRecordCompileInputs
        // for every project in the build graph (captures const-only, enum-only, and assembly-attribute files
        // that emit no PDB sequence points).
        if (Directory.Exists(compileInputsDir))
        {
            foreach (var manifestFile in Directory.EnumerateFiles(compileInputsDir, "*.inputs.txt").Order(StringComparer.Ordinal))
            {
                string? projectIntermediate = null;
                var compilePaths = new List<string>();
                foreach (var rawLine in File.ReadLines(manifestFile))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("PROJECT|", StringComparison.Ordinal))
                    {
                        var p = line["PROJECT|".Length..];
                        if (File.Exists(p)) files.Add(Path.GetFullPath(p));
                    }
                    else if (line.StartsWith("INTERMEDIATE|", StringComparison.Ordinal))
                    {
                        var dir = line["INTERMEDIATE|".Length..];
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            projectIntermediate = NormalizeDirectoryPrefix(dir);
                            intermediateRoots.Add(projectIntermediate);
                        }
                    }
                    else if (line.StartsWith("COMPILE|", StringComparison.Ordinal))
                    {
                        compilePaths.Add(line["COMPILE|".Length..]);
                    }
                }

                foreach (var compilePath in compilePaths)
                {
                    if (!File.Exists(compilePath)) continue;
                    var full = Path.GetFullPath(compilePath);
                    if (projectIntermediate is not null &&
                        full.StartsWith(projectIntermediate, StringComparison.Ordinal))
                        continue;
                    files.Add(full);
                }
            }
        }

        // 2. Fallback union with Portable PDB sequence-point documents (excluding obj/ intermediates).
        using var implSet = CecilModel.ReadImplementationAssemblies(
            primaryAssemblyPath,
            companionPaths,
            prepared.ReferenceDirectories.Prepend(Path.GetDirectoryName(prepared.CompileReferenceAssemblyPath)!),
            readSymbols: true);
        foreach (var module in implSet.Modules)
        {
            foreach (var type in module.AllTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.DebugInformation.HasSequencePoints) continue;
                    foreach (var sp in method.DebugInformation.SequencePoints)
                    {
                        var url = sp.Document?.Url;
                        if (string.IsNullOrWhiteSpace(url) || !File.Exists(url)) continue;
                        var full = Path.GetFullPath(url);
                        if (intermediateRoots.Any(root => full.StartsWith(root, StringComparison.Ordinal)))
                            continue;
                        files.Add(full);
                    }
                }
            }
        }
        return files.Order(StringComparer.Ordinal).ToList();
    }

    private static string NormalizeDirectoryPrefix(string dir)
    {
        var full = Path.GetFullPath(dir);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static void CollectProjectGraphFiles(string projectPath, HashSet<string> files)
    {
        var full = Path.GetFullPath(projectPath);
        if (!File.Exists(full) || !files.Add(full))
            return;
        try
        {
            var doc = XDocument.Load(full);
            var dir = Path.GetDirectoryName(full)!;
            foreach (var projRef in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = projRef.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include)) continue;
                var normalized = include.Replace('\\', Path.DirectorySeparatorChar);
                var resolved = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(dir, normalized));
                if (File.Exists(resolved))
                    CollectProjectGraphFiles(resolved, files);
            }
        }
        catch
        {
            // Non-fatal: MSBuild compile-inputs manifests and PDB documents still capture compiled source files.
        }
    }

    private static string EscapeMsBuildPropertyValue(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
             .Replace(";", "%3B", StringComparison.Ordinal)
             .Replace("\"", "%22", StringComparison.Ordinal);

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            return reader.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
