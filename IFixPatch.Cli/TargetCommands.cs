using System.CommandLine;
using System.Text.Json;
using IFixPatch.Build;

namespace IFixPatch.Cli;

internal static class TargetCommands
{
    public static Command Build(Action<int> setExit)
    {
        var group = new Command("target", "Inspect, prepare, and build adapters for a host DummyDll or target profile");
        group.AddCommand(BuildPrepare(setExit));
        group.AddCommand(BuildInspect(setExit));
        group.AddCommand(BuildAdapter(setExit));
        return group;
    }

    private static Command BuildPrepare(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory or target/profile JSON file");
        var outputOpt = new Option<string>(["-o", "--output"], "Output directory for prepared artifacts") { IsRequired = true };
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");
        var knownPatchOpt = new Option<string?>("--known-patch", "Optional official patch.bytes for magic/identity verification");

        var cmd = new Command("prepare", "Prepare clean shell, compile reference, catalogs, injection layout, and adapter core source")
        {
            targetArg, outputOpt, assemblyOpt, knownPatchOpt,
        };
        cmd.SetHandler((string target, string output, string? assembly, string? knownPatch) =>
            setExit(CliProgram.Guard(() =>
            {
                var profile = TargetResolver.LoadProfile(target, new TargetResolveOptions
                {
                    AssemblyName = assembly,
                    KnownPatchPath = knownPatch,
                });
                var outDir = Path.GetFullPath(output);
                var prepared = new AssemblyPreparer().Prepare(profile, Path.GetFullPath(target), outDir);
                Console.WriteLine($"prepared: {Path.Combine(outDir, "prepared-profile.json")}");
                Console.WriteLine($"clean shell: {prepared.CleanAssemblyPath}");
                Console.WriteLine($"compile reference: {prepared.CompileReferenceAssemblyPath}");
                Console.WriteLine($"field catalog: {prepared.FieldCatalogPath}");
                return 0;
            })), targetArg, outputOpt, assemblyOpt, knownPatchOpt);
        return cmd;
    }

    private static Command BuildInspect(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var methodsOpt = new Option<string?>("--methods", "Filter methods by substring (empty string for all)");
        var fieldsOpt = new Option<string?>("--fields", "Filter fields by type/name substring (empty string for all)");
        var bridgesOpt = new Option<bool>("--bridges", "List supported ILFixInterfaceBridge interfaces");
        var wrappersOpt = new Option<bool>("--wrappers", "List supported ILFixDynamicMethodWrapper signatures");
        var limitOpt = new Option<int>("--limit", () => 50, "Maximum number of methods/fields to return");
        var jsonOpt = new Option<bool>("--json", "Emit JSON output");
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");
        var knownPatchOpt = new Option<string?>("--known-patch", "Optional official patch.bytes for magic/identity verification");

        var cmd = new Command("inspect", "Query target methods, IDMAP slots, fields, bridge interfaces, and delegate wrappers")
        {
            targetArg, methodsOpt, fieldsOpt, bridgesOpt, wrappersOpt, limitOpt, jsonOpt, cacheDirOpt, assemblyOpt, knownPatchOpt,
        };
        cmd.SetHandler((context) =>
        {
            var target = context.ParseResult.GetValueForArgument(targetArg);
            var methods = context.ParseResult.GetValueForOption(methodsOpt);
            var fields = context.ParseResult.GetValueForOption(fieldsOpt);
            var bridges = context.ParseResult.GetValueForOption(bridgesOpt);
            var wrappers = context.ParseResult.GetValueForOption(wrappersOpt);
            var limit = context.ParseResult.GetValueForOption(limitOpt);
            var json = context.ParseResult.GetValueForOption(jsonOpt);
            var cacheDir = context.ParseResult.GetValueForOption(cacheDirOpt);
            var assembly = context.ParseResult.GetValueForOption(assemblyOpt);
            var knownPatch = context.ParseResult.GetValueForOption(knownPatchOpt);

            setExit(CliProgram.Guard(() =>
            {
                var resolved = TargetResolver.ResolvePrepared(target, new TargetResolveOptions
                {
                    CacheDirectory = cacheDir,
                    AssemblyName = assembly,
                    KnownPatchPath = knownPatch,
                });
                var result = TargetInspector.Inspect(resolved.Prepared, new TargetInspectQuery
                {
                    MethodsPattern = methods,
                    FieldsPattern = fields,
                    IncludeBridges = bridges,
                    IncludeWrappers = wrappers,
                    Limit = limit,
                });

                var anySection = result.Methods is not null || result.Fields is not null || result.BridgeInterfaces is not null || result.DynamicWrappers is not null;
                if (!anySection)
                {
                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(result.Summary, SourceBuilderJson.Options));
                    }
                    else
                    {
                        Console.WriteLine($"profile: {result.Summary.Profile}");
                        Console.WriteLine($"target: {result.Summary.TargetAssembly}");
                        Console.WriteLine($"methods: {result.Summary.Methods} (IDMAP slots: {result.Summary.IdMapSlots})");
                        Console.WriteLine($"fields: {result.Summary.Fields} across {result.Summary.FieldTypes} types");
                        Console.WriteLine($"bridge interfaces: {result.Summary.BridgeInterfaces}");
                        Console.WriteLine($"dynamic wrappers: {result.Summary.DynamicWrappers}");
                        if (result.Summary.KnownPatchMagic is not null)
                            Console.WriteLine($"known patch magic: {result.Summary.KnownPatchMagic}");
                    }
                    return 0;
                }

                if (json)
                {
                    var payload = new Dictionary<string, object>();
                    if (result.Methods is not null) payload["methods"] = result.Methods;
                    if (result.Fields is not null) payload["fields"] = result.Fields;
                    if (result.BridgeInterfaces is not null) payload["bridgeInterfaces"] = result.BridgeInterfaces;
                    if (result.DynamicWrappers is not null) payload["dynamicWrappers"] = result.DynamicWrappers;
                    Console.WriteLine(JsonSerializer.Serialize(payload, SourceBuilderJson.Options));
                    return 0;
                }

                if (result.Methods is not null)
                {
                    Console.WriteLine($"methods ({result.Methods.Count}, limit {result.Limit}):");
                    foreach (var entry in result.Methods)
                    {
                        var slotText = entry.NativeSlot is int slot ? $"slot={slot}" : "unmapped";
                        Console.WriteLine($"  [{slotText}] {entry.Signature}");
                    }
                }
                if (result.Fields is not null)
                {
                    Console.WriteLine($"fields ({result.Fields.Count}, limit {result.Limit}):");
                    foreach (var entry in result.Fields)
                    {
                        var flags = new List<string> { entry.Visibility };
                        if (entry.IsStatic) flags.Add("static");
                        if (entry.IsInitOnly) flags.Add("readonly");
                        if (entry.IsLiteral) flags.Add("const");
                        if (entry.IsBackingField) flags.Add($"backing:{entry.BackedProperty}");
                        Console.WriteLine($"  {entry.DeclaringType}::{entry.Name} : {entry.FieldType} [{string.Join(", ", flags)}]");
                    }
                }
                if (result.BridgeInterfaces is not null)
                {
                    Console.WriteLine($"bridge interfaces ({result.BridgeInterfaces.Count}):");
                    foreach (var itf in result.BridgeInterfaces)
                        Console.WriteLine($"  {itf}");
                }
                if (result.DynamicWrappers is not null)
                {
                    Console.WriteLine($"dynamic wrappers ({result.DynamicWrappers.Count}):");
                    foreach (var wrapper in result.DynamicWrappers)
                    {
                        var parms = string.Join(", ", wrapper.Parameters.Select(p =>
                            $"{(p.IsOut ? "out " : p.IsIn ? "in " : "")}{p.Type}"));
                        Console.WriteLine($"  {wrapper.Name}: {wrapper.ReturnType} ({parms})");
                    }
                }
                return 0;
            }));
        });
        return cmd;
    }

    private static Command BuildAdapter(Action<int> setExit)
    {
        var targetArg = new Argument<string>("target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var outputOpt = new Option<string>(["-o", "--output"], "Output directory for IFix.dll") { IsRequired = true };
        var projectOpt = new Option<string?>("--project", "Path to InjectFix.Cli.csproj");
        var rootOpt = new Option<string?>("--injectfix-root", "Path to upstream InjectFix source checkout");
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");

        var cmd = new Command("adapter", "Build the version-matched InjectFix CLI adapter")
        {
            targetArg, outputOpt, projectOpt, rootOpt, cacheDirOpt, assemblyOpt,
        };
        cmd.SetHandler(async (string target, string output, string? project, string? injectFixRoot, string? cacheDir, string? assembly) =>
            setExit(await CliProgram.GuardAsync(async () =>
            {
                var resolved = TargetResolver.ResolvePrepared(target, new TargetResolveOptions
                {
                    CacheDirectory = cacheDir,
                    AssemblyName = assembly,
                });
                var result = await PatchGenerator.BuildAdapterAsync(
                    resolved.Prepared,
                    output,
                    new AdapterBuildOptions { ProjectPath = project, InjectFixRoot = injectFixRoot });
                Console.WriteLine($"adapter: {result.AssemblyPath}");
                return 0;
            })), targetArg, outputOpt, projectOpt, rootOpt, cacheDirOpt, assemblyOpt);
        return cmd;
    }
}
