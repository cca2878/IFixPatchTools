using System.CommandLine;
using System.Text;
using System.Text.Json;
using IFixPatch.Build;

namespace IFixPatch.Cli;

internal static class SourceCommands
{
    public static Command Build(Action<int> setExit)
    {
        var group = new Command("source", "Compile C# patch sources, scaffold stubs, generate, pack, and diff build reports");
        group.AddCommand(BuildPack(setExit));
        group.AddCommand(BuildCompile(setExit));
        group.AddCommand(BuildGenerate(setExit));
        group.AddCommand(BuildScaffold(setExit));
        group.AddCommand(BuildDiff(setExit));
        return group;
    }

    private static Command BuildPack(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var manifestArg = new Argument<string>("source", "Path to C# patch project (*.csproj) or patch.json manifest");
        var outputOpt = new Option<string>(["-o", "--output"], "Output path for patch.bytes") { IsRequired = true };
        var workOpt = new Option<string?>("--work-dir", "Working directory for cached prepare/adapter/build outputs");
        var injectFixOpt = new Option<string?>("--injectfix", "Path to prebuilt IFix.dll adapter");
        var rootOpt = new Option<string?>("--injectfix-root", "Path to upstream InjectFix source checkout");
        var projectOpt = new Option<string?>("--project", "Path to InjectFix.Cli.csproj");
        var metaDirsOpt = new Option<string[]>("--metadata-dir", "Additional DummyDll metadata directory to audit during verify (repeatable)") { AllowMultipleArgumentsPerToken = false };
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");
        var knownPatchOpt = new Option<string?>("--known-patch", "Optional official patch.bytes for magic/identity verification");
        var propOpt = new Option<string[]>(["-p", "--property"], "MSBuild property for .csproj builds in KEY=VALUE form (repeatable)") { AllowMultipleArgumentsPerToken = false };

        var cmd = new Command("pack", "Run prepare -> adapter -> compile -> generate -> verify with incremental caching")
        {
            targetArg, manifestArg, outputOpt, workOpt, injectFixOpt, rootOpt, projectOpt, metaDirsOpt, assemblyOpt, knownPatchOpt, propOpt,
        };
        cmd.SetHandler(async (context) =>
        {
            var target = context.ParseResult.GetValueForArgument(targetArg);
            var manifest = context.ParseResult.GetValueForArgument(manifestArg);
            var output = context.ParseResult.GetValueForOption(outputOpt)!;
            var workDir = context.ParseResult.GetValueForOption(workOpt);
            var injectFix = context.ParseResult.GetValueForOption(injectFixOpt);
            var injectFixRoot = context.ParseResult.GetValueForOption(rootOpt);
            var project = context.ParseResult.GetValueForOption(projectOpt);
            var metaDirs = context.ParseResult.GetValueForOption(metaDirsOpt) ?? [];
            var assembly = context.ParseResult.GetValueForOption(assemblyOpt);
            var knownPatch = context.ParseResult.GetValueForOption(knownPatchOpt);
            var rawProps = context.ParseResult.GetValueForOption(propOpt) ?? [];

            setExit(await CliProgram.GuardAsync(async () =>
            {
                var result = await PatchPacker.PackAsync(new PackOptions
                {
                    TargetPath = target,
                    ManifestPath = manifest,
                    OutputPatchPath = output,
                    WorkDirectory = workDir,
                    InjectFixPath = injectFix,
                    InjectFixRoot = injectFixRoot,
                    AdapterProjectPath = project,
                    ExtraMetadataDirectories = metaDirs,
                    TargetOptions = new TargetResolveOptions
                    {
                        AssemblyName = assembly,
                        KnownPatchPath = knownPatch,
                    },
                    ProjectOptions = ParseProjectOptions(rawProps),
                });

                Console.WriteLine(result.PreparedFromCache
                    ? $"prepare: cached ({result.PreparedProfilePath})"
                    : $"prepared: {result.PreparedProfilePath}");
                Console.WriteLine(result.AdapterFromCache
                    ? $"adapter: cached ({result.AdapterPath})"
                    : $"adapter: {result.AdapterPath}");

                PrintBuildReport(result.BuildReport);
                if (result.BuildFailed)
                {
                    var failed = result.BuildReport.Diagnostics.Count(d => d.Severity == "fail");
                    Console.Error.WriteLine($"error: {failed} build check(s) failed; generate will refuse this build report.");
                    return 2;
                }

                Console.WriteLine($"patch: {result.PatchPath}");
                Console.WriteLine(result.VerificationReport!.IsValid
                    ? $"verified: {result.VerificationReportPath}"
                    : $"verification failed: {result.VerificationReportPath}");
                Console.WriteLine($"provenance: {result.ProvenancePath}");
                return result.Succeeded ? 0 : 2;
            }));
        });
        return cmd;
    }

    private static Command BuildCompile(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var manifestArg = new Argument<string>("source", "Path to C# patch project (*.csproj) or patch.json manifest");
        var outputOpt = new Option<string>(["-o", "--output"], "Output directory for compile/graft artifacts") { IsRequired = true };
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");
        var knownPatchOpt = new Option<string?>("--known-patch", "Optional official patch.bytes for magic/identity verification");
        var propOpt = new Option<string[]>(["-p", "--property"], "MSBuild property for .csproj builds in KEY=VALUE form (repeatable)") { AllowMultipleArgumentsPerToken = false };

        var cmd = new Command("compile", "Compile C# patch sources, graft IL bodies, and run VM/size diagnostics")
        {
            targetArg, manifestArg, outputOpt, cacheDirOpt, assemblyOpt, knownPatchOpt, propOpt,
        };
        cmd.SetHandler((string target, string manifest, string output, string? cacheDir, string? assembly, string? knownPatch, string[] rawProps) =>
            setExit(CliProgram.Guard(() =>
            {
                var resolved = TargetResolver.ResolvePrepared(target, new TargetResolveOptions
                {
                    CacheDirectory = cacheDir,
                    AssemblyName = assembly,
                    KnownPatchPath = knownPatch,
                });
                var report = new BuildPipeline().Build(
                    resolved.PreparedProfilePath,
                    manifest,
                    output,
                    ParseProjectOptions(rawProps));
                PrintBuildReport(report);
                var failed = report.Diagnostics.Count(d => d.Severity == "fail");
                if (failed == 0) return 0;
                Console.Error.WriteLine($"error: {failed} build check(s) failed; generate will refuse this build report.");
                return 2;
            })), targetArg, manifestArg, outputOpt, cacheDirOpt, assemblyOpt, knownPatchOpt, propOpt);
        return cmd;
    }

    private static ProjectBuildOptions? ParseProjectOptions(string[] rawProperties)
    {
        if (rawProperties.Length == 0)
            return null;
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in rawProperties)
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0)
                throw new InvalidDataException($"Invalid --property value '{entry}'; expected KEY=VALUE.");
            var key = entry[..eq].Trim();
            if (key.Length == 0)
                throw new InvalidDataException($"Invalid --property value '{entry}'; property name cannot be empty.");
            props[key] = entry[(eq + 1)..];
        }
        return new ProjectBuildOptions { Properties = props };
    }

    private static Command BuildGenerate(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var reportArg = new Argument<string>("build-report", "Path to build-report.json");
        var outputOpt = new Option<string>(["-o", "--output"], "Output path for patch.bytes") { IsRequired = true };
        var injectFixOpt = new Option<string?>("--injectfix", "Path to prebuilt IFix.dll adapter");
        var rootOpt = new Option<string?>("--injectfix-root", "Path to upstream InjectFix source checkout");
        var projectOpt = new Option<string?>("--project", "Path to InjectFix.Cli.csproj when building adapter automatically");
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");

        var cmd = new Command("generate", "Emit verified patch.bytes from a build report via InjectFix")
        {
            targetArg, reportArg, outputOpt, injectFixOpt, rootOpt, projectOpt, cacheDirOpt, assemblyOpt,
        };
        cmd.SetHandler(async (context) =>
        {
            var target = context.ParseResult.GetValueForArgument(targetArg);
            var report = context.ParseResult.GetValueForArgument(reportArg);
            var output = context.ParseResult.GetValueForOption(outputOpt)!;
            var injectFix = context.ParseResult.GetValueForOption(injectFixOpt);
            var injectFixRoot = context.ParseResult.GetValueForOption(rootOpt);
            var project = context.ParseResult.GetValueForOption(projectOpt);
            var cacheDir = context.ParseResult.GetValueForOption(cacheDirOpt);
            var assembly = context.ParseResult.GetValueForOption(assemblyOpt);

            setExit(await CliProgram.GuardAsync(async () =>
            {
                var resolved = TargetResolver.ResolvePrepared(target, new TargetResolveOptions
                {
                    CacheDirectory = cacheDir,
                    AssemblyName = assembly,
                });
                var result = await PatchGenerator.GenerateAsync(
                    resolved.PreparedProfilePath,
                    report,
                    output,
                    new GenerateOptions
                    {
                        InjectFixPath = injectFix,
                        InjectFixRoot = injectFixRoot,
                        AdapterProjectPath = project,
                    });
                Console.WriteLine($"patch: {result.PatchPath}");
                return 0;
            }));
        });
        return cmd;
    }

    private static Command BuildScaffold(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var sigOpt = new Option<string>(["-s", "--signature"], "Exact Cecil method signature from target catalog") { IsRequired = true };
        var nsOpt = new Option<string>("--namespace", () => "Patch", "Namespace for generated stub class");
        var clsOpt = new Option<string>("--class", () => "PatchImpl", "Static partial class name for generated stub");
        var nameOpt = new Option<string?>("--name", "Optional implementation method name (defaults to target name)");
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");

        var cmd = new Command("scaffold", "Generate a C# patch stub and patch.json binding for a target method")
        {
            targetArg, sigOpt, nsOpt, clsOpt, nameOpt, cacheDirOpt, assemblyOpt,
        };
        cmd.SetHandler((string target, string signature, string ns, string cls, string? name, string? cacheDir, string? assembly) =>
            setExit(CliProgram.Guard(() =>
            {
                var resolved = TargetResolver.ResolvePrepared(target, new TargetResolveOptions
                {
                    CacheDirectory = cacheDir,
                    AssemblyName = assembly,
                });
                var result = TargetInspector.Scaffold(resolved.Prepared, new ScaffoldOptions
                {
                    TargetSignature = signature,
                    Namespace = ns,
                    ClassName = cls,
                    MethodName = name,
                });
                Console.Write(result.CSharpCode);
                return 0;
            })), targetArg, sigOpt, nsOpt, clsOpt, nameOpt, cacheDirOpt, assemblyOpt);
        return cmd;
    }

    private static Command BuildDiff(Action<int> setExit)
    {
        var leftArg = new Argument<string>("left-report", "Baseline build-report.json");
        var rightArg = new Argument<string>("right-report", "Target build-report.json");
        var jsonOpt = new Option<bool>("--json", "Emit JSON diff");
        var outputOpt = new Option<string?>(["-o", "--output"], "Output file path (default stdout)");

        var cmd = new Command("diff", "Compare two build-report.json files (bindings, slots, helpers, stack, generics)")
        {
            leftArg, rightArg, jsonOpt, outputOpt,
        };
        cmd.SetHandler((string left, string right, bool json, string? output) =>
            setExit(CliProgram.Guard(() =>
            {
                var diff = BuildReportDiff.CompareFiles(left, right);
                string rendered;
                if (json)
                {
                    rendered = JsonSerializer.Serialize(diff, BuildJson.Options) + Environment.NewLine;
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("Build Report Diff");
                    sb.AppendLine($"  bindings : {diff.Bindings.LeftCount} -> {diff.Bindings.RightCount} (+{diff.Bindings.Added.Count} / -{diff.Bindings.Removed.Count}, slot changes: {diff.Bindings.SlotChanges.Count}, body size changes: {diff.Bindings.InstructionChanges.Count})");
                    sb.AppendLine($"  helpers  : {diff.Helpers.LeftCount} -> {diff.Helpers.RightCount} ({diff.Helpers.Delta:+#;-#;0})");
                    sb.AppendLine($"  new types: {diff.NewTypes.LeftCount} -> {diff.NewTypes.RightCount} (+{diff.NewTypes.Added.Count} / -{diff.NewTypes.Removed.Count})");
                    sb.AppendLine($"  stack    : {diff.EvaluationStack.LeftSlots}/{diff.EvaluationStack.LeftLimit} ({diff.EvaluationStack.LeftPercent}%) -> {diff.EvaluationStack.RightSlots}/{diff.EvaluationStack.RightLimit} ({diff.EvaluationStack.RightPercent}%)");
                    sb.AppendLine($"  generics : {diff.GenericInstances.LeftCount} -> {diff.GenericInstances.RightCount} (+{diff.GenericInstances.Added.Count} / -{diff.GenericInstances.Removed.Count}, newly unproven: {diff.GenericInstances.NewlyUnproven.Count})");
                    sb.AppendLine($"  diags    : {diff.Diagnostics.LeftCount} -> {diff.Diagnostics.RightCount}");
                    foreach (var s in diff.Bindings.SlotChanges)
                        sb.AppendLine($"  ! slot changed: {s.Target}: {s.LeftSlot} -> {s.RightSlot}");
                    foreach (var a in diff.Bindings.Added)
                        sb.AppendLine($"  + binding: {a}");
                    foreach (var r in diff.Bindings.Removed)
                        sb.AppendLine($"  - binding: {r}");
                    foreach (var g in diff.GenericInstances.NewlyUnproven)
                        sb.AppendLine($"  ? newly unproven generic: {g}");
                    rendered = sb.ToString();
                }

                if (output is not null)
                {
                    var outPath = Path.GetFullPath(output);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    File.WriteAllText(outPath, rendered);
                }
                else
                {
                    Console.Write(rendered);
                }
                return 0;
            })), leftArg, rightArg, jsonOpt, outputOpt);
        return cmd;
    }

    private static void PrintBuildReport(BuildReport report)
    {
        foreach (var diagnostic in report.Diagnostics)
            Console.Error.WriteLine(
                $"{diagnostic.Severity}: [{diagnostic.Rule}] " +
                (diagnostic.Method is null ? "" : diagnostic.Method + ": ") + diagnostic.Message);

        Console.WriteLine($"implementation: {report.ImplementationAssembly}");
        Console.WriteLine($"grafted assembly: {report.GraftedAssembly}");
        Console.WriteLine($"process config: {report.ProcessConfig}");
        Console.WriteLine(
            $"evaluation stack: {report.Size.DeepestChainSlots}/{report.Size.EvaluationStackLimit} slots " +
            $"({report.Size.DeepestChainPercent}%) on the deepest bounded chain" +
            (report.Size.ChainBounded ? "" : "; some call paths have no static bound"));
    }
}
