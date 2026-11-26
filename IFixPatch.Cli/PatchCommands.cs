using System.CommandLine;
using System.Text;
using System.Text.Json;
using IFixPatch.Build;
using IFixPatch.Core;
using IFixPatch.Core.IR;
using IFixPatch.Decompile;

namespace IFixPatch.Cli;

internal static class PatchCommands
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Command Build(Action<int> setExit)
    {
        var group = new Command("patch", "Inspect, verify, diff, merge, decompile, disassemble, assemble, and rebuild *.patch.bytes");
        group.AddCommand(BuildInfo(setExit));
        group.AddCommand(BuildVerify(setExit));
        group.AddCommand(BuildDiff(setExit));
        group.AddCommand(BuildDecompile(setExit));
        group.AddCommand(BuildDisasm(setExit));
        group.AddCommand(BuildAssemble(setExit));
        group.AddCommand(BuildExport(setExit));
        group.AddCommand(BuildRepatch(setExit));
        group.AddCommand(BuildValidate(setExit));
        group.AddCommand(BuildMerge(setExit));
        return group;
    }

    private static IMetadataSource? CreateMetadataSource(string? targetPath, FileInfo? dump, TextWriter err)
    {
        if (targetPath is not null && dump is not null)
        {
            err.WriteLine("error: --target and --dump are mutually exclusive.");
            return null;
        }
        try
        {
            if (targetPath is not null)
                return TargetResolver.OpenMetadata(targetPath);
            if (dump is not null)
            {
                if (!dump.Exists) { err.WriteLine($"error: dump.cs does not exist: {dump.FullName}"); return null; }
                return new DumpCsSource(dump.FullName);
            }
        }
        catch (Exception e)
        {
            err.WriteLine($"error: failed to load metadata source: {e.Message}");
            return null;
        }
        return null;
    }

    private static OpCodeMap ResolveOpcodeMap(FileInfo? opcodeMapFile, IMetadataSource? types, TextWriter err, out bool ok)
    {
        ok = true;
        try
        {
            if (opcodeMapFile is not null)
            {
                if (!opcodeMapFile.Exists) { err.WriteLine($"error: opcode map file does not exist: {opcodeMapFile.FullName}"); ok = false; return new OpCodeMap(); }
                return OpCodeMap.FromFile(opcodeMapFile.FullName);
            }
            return types?.TryGetOpCodeMap() ?? new OpCodeMap();
        }
        catch (Exception e)
        {
            err.WriteLine($"error: failed to load opcode map: {e.Message}");
            ok = false;
            return new OpCodeMap();
        }
    }

    private static Command BuildInfo(Action<int> setExit)
    {
        var patchArg = new Argument<FileInfo>("patch", "Patch binary path (*.patch.bytes)");
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file (read-only parse/disasm)");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");
        var jsonOpt = new Option<bool>("--json", "Emit JSON summary");
        var outputOpt = new Option<FileInfo?>(["-o", "--output"], "Output file (default stdout)");

        var cmd = new Command("info", "Display patch header, fix list, strings, storeys, and metadata summary")
        {
            patchArg, targetOpt, dumpOpt, opcodeOpt, jsonOpt, outputOpt,
        };
        cmd.SetHandler((FileInfo patch, string? target, FileInfo? dump, FileInfo? opcodeMap, bool json, FileInfo? output) =>
            setExit(RunInfo(patch, target, dump, opcodeMap, json, output)),
            patchArg, targetOpt, dumpOpt, opcodeOpt, jsonOpt, outputOpt);
        return cmd;
    }

    private static Command BuildVerify(Action<int> setExit)
    {
        var patchArg = new Argument<string>("patch", "Patch binary path (*.patch.bytes)");
        var targetOpt = new Option<string>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json") { IsRequired = true };
        var reportOpt = new Option<string?>("--build-report", "Optional build-report.json for binding/helper reconciliation");
        var outputOpt = new Option<string?>(["-o", "--output"], "Output path for verification JSON report");
        var jsonOpt = new Option<bool>("--json", "Print verification JSON report to stdout (when -o is not set)");
        var metaDirsOpt = new Option<string[]>("--metadata-dir", "Additional DummyDll directory to audit (repeatable)") { AllowMultipleArgumentsPerToken = false };
        var cacheDirOpt = new Option<string?>("--cache-dir", "Cache directory for auto-prepared target metadata");
        var assemblyOpt = new Option<string?>("--assembly", "Target injected assembly name when DummyDll contains multiple");

        var cmd = new Command("verify", "Offline-verify patch structure, round-trip, VM hazards, loader metadata, and optional build bindings")
        {
            patchArg, targetOpt, reportOpt, outputOpt, jsonOpt, metaDirsOpt, cacheDirOpt, assemblyOpt,
        };
        cmd.SetHandler((context) =>
        {
            var patchPath = context.ParseResult.GetValueForArgument(patchArg);
            var target = context.ParseResult.GetValueForOption(targetOpt)!;
            var buildReport = context.ParseResult.GetValueForOption(reportOpt);
            var output = context.ParseResult.GetValueForOption(outputOpt);
            var json = context.ParseResult.GetValueForOption(jsonOpt);
            var metaDirs = context.ParseResult.GetValueForOption(metaDirsOpt) ?? [];
            var cacheDir = context.ParseResult.GetValueForOption(cacheDirOpt);
            var assembly = context.ParseResult.GetValueForOption(assemblyOpt);

            setExit(CliProgram.Guard(() =>
            {
                var fullPatch = Path.GetFullPath(patchPath);
                var fullTarget = Path.GetFullPath(target);
                PatchVerificationReport report;

                var usePrepared = buildReport is not null || !Directory.Exists(fullTarget);
                if (usePrepared)
                {
                    var resolved = TargetResolver.ResolvePrepared(fullTarget, new TargetResolveOptions
                    {
                        CacheDirectory = cacheDir,
                        AssemblyName = assembly,
                    });
                    report = BuildPatchVerifier.Verify(resolved.Prepared, fullPatch, new BuildPatchVerifyOptions
                    {
                        BuildReportPath = buildReport,
                        ExtraMetadataDirectories = metaDirs,
                    });
                }
                else
                {
                    using var metadata = new DummyDllSource(fullTarget);
                    report = PatchVerifier.Verify(fullPatch, metadata, new PatchVerifyOptions
                    {
                        ExtraMetadataDirectories = metaDirs,
                    });
                }

                var serialized = JsonSerializer.Serialize(report, BuildJson.Options);
                if (output is not null)
                {
                    var outPath = Path.GetFullPath(output);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    File.WriteAllText(outPath, serialized);
                    Console.WriteLine(report.IsValid ? $"verified: {outPath}" : $"verification failed: {outPath}");
                }
                else if (json)
                {
                    Console.WriteLine(serialized);
                }
                else
                {
                    var defaultOut = fullPatch + ".verify.json";
                    Directory.CreateDirectory(Path.GetDirectoryName(defaultOut)!);
                    File.WriteAllText(defaultOut, serialized);
                    Console.WriteLine(report.IsValid ? $"verified: {defaultOut}" : $"verification failed: {defaultOut}");
                }
                return report.IsValid ? 0 : 2;
            }));
        });
        return cmd;
    }

    private static Command BuildDiff(Action<int> setExit)
    {
        var leftArg = new Argument<FileInfo>("left", "Baseline patch (*.patch.bytes)");
        var rightArg = new Argument<FileInfo>("right", "Target patch (*.patch.bytes)");
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");
        var jsonOpt = new Option<bool>("--json", "Emit JSON diff");
        var outputOpt = new Option<FileInfo?>(["-o", "--output"], "Output file (default stdout)");

        var cmd = new Command("diff", "Compare two patch binaries (fixes, methods, new classes, externs, strings)")
        {
            leftArg, rightArg, targetOpt, dumpOpt, opcodeOpt, jsonOpt, outputOpt,
        };
        cmd.SetHandler((FileInfo left, FileInfo right, string? target, FileInfo? dump, FileInfo? opcodeMap, bool json, FileInfo? output) =>
            setExit(RunDiff(left, right, target, dump, opcodeMap, json, output)),
            leftArg, rightArg, targetOpt, dumpOpt, opcodeOpt, jsonOpt, outputOpt);
        return cmd;
    }

    private static Command BuildDecompile(Action<int> setExit)
    {
        var patchArg = new Argument<FileInfo>("patch", "Patch binary path (*.patch.bytes)");
        var targetOpt = new Option<string>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json") { IsRequired = true };
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");
        var outputOpt = new Option<FileInfo>(["--output", "-o"], "Output C# file path") { IsRequired = true };

        var cmd = new Command("decompile", "Transpile VM methods to CIL and decompile to readable C#")
        {
            patchArg, targetOpt, opcodeOpt, outputOpt,
        };
        cmd.SetHandler((FileInfo patch, string target, FileInfo? opcodeMap, FileInfo output) =>
            setExit(RunDecompile(patch, target, opcodeMap, output)),
            patchArg, targetOpt, opcodeOpt, outputOpt);
        return cmd;
    }

    private static Command BuildDisasm(Action<int> setExit)
    {
        var patchArg = new Argument<FileInfo>("patch", "Patch binary path (*.patch.bytes)");
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file (read-only parse/disasm)");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");
        var methodOpt = new Option<string[]>("--method", "Filter specific method ID(s) or fix signature substring(s) (repeatable)") { AllowMultipleArgumentsPerToken = false };
        var outputOpt = new Option<FileInfo?>(["-o", "--output"], "Output IL text path (default stdout)");

        var cmd = new Command("disasm", "Disassemble patch into canonical editable IL overlay text (.il, round-trips via patch assemble)")
        {
            patchArg, targetOpt, dumpOpt, opcodeOpt, methodOpt, outputOpt,
        };
        cmd.SetHandler((FileInfo patch, string? target, FileInfo? dump, FileInfo? opcodeMap, string[] methods, FileInfo? output) =>
            setExit(RunDisasm(patch, target, dump, opcodeMap, methods, output)),
            patchArg, targetOpt, dumpOpt, opcodeOpt, methodOpt, outputOpt);
        return cmd;
    }

    private static Command BuildAssemble(Action<int> setExit)
    {
        var ilArg = new Argument<string>("il", "Editable IL overlay file (*.il) or '-' to read from stdin");
        var baseOpt = new Option<FileInfo>("--base", "Base patch binary owning unchanged methods and side tables") { IsRequired = true };
        var outputOpt = new Option<FileInfo>(["--output", "-o"], "Output patch binary path") { IsRequired = true };
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");

        var cmd = new Command("assemble", "Apply edited IL overlay over a base patch into *.patch.bytes")
        {
            ilArg, baseOpt, outputOpt, targetOpt, dumpOpt, opcodeOpt,
        };
        cmd.SetHandler((string input, FileInfo basis, FileInfo output, string? target, FileInfo? dump, FileInfo? opcodeMap) =>
            setExit(CliProgram.Guard(() =>
            {
                var source = CreateMetadataSource(target, dump, Console.Error);
                using var metadataLifetime = source as IDisposable;
                if ((target is not null || dump is not null) && source is null) return 2;
                var map = ResolveOpcodeMap(opcodeMap, source, Console.Error, out var ok);
                if (!ok) return 2;

                var text = input == "-"
                    ? Console.In.ReadToEnd()
                    : File.ReadAllText(Path.GetFullPath(input));
                var patch = PatchReader.ReadFile(basis.FullName, source);
                var rebuilt = PatchTextAssembly.Assemble(text, patch, map, out var effectiveMap);
                PatchWriter.WriteValidatedFile(output.FullName, rebuilt, effectiveMap);
                Console.WriteLine($"assembled {rebuilt.Methods.Count} methods -> {output.FullName}");
                return 0;
            }, validationExitCode: 2)), ilArg, baseOpt, outputOpt, targetOpt, dumpOpt, opcodeOpt);
        return cmd;
    }

    private static Command BuildExport(Action<int> setExit)
    {
        var patchArg = new Argument<FileInfo>("patch", "Patch binary path (*.patch.bytes)");
        var outputOpt = new Option<FileInfo>(["--output", "-o"], "Output IR JSON path (*.ir.json)") { IsRequired = true };
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");

        var cmd = new Command("export", "Export patch binary to self-contained canonical IR (*.ir.json)")
        {
            patchArg, outputOpt, targetOpt, dumpOpt, opcodeOpt,
        };
        cmd.SetHandler((FileInfo patch, FileInfo output, string? target, FileInfo? dump, FileInfo? opcodeMap) =>
            setExit(RunExport(patch, output, opcodeMap, target, dump)),
            patchArg, outputOpt, targetOpt, dumpOpt, opcodeOpt);
        return cmd;
    }

    private static Command BuildRepatch(Action<int> setExit)
    {
        var irOpt = new Option<FileInfo?>("--ir", "Canonical IR JSON input (*.ir.json)");
        var patchOpt = new Option<FileInfo?>("--patch", "Binary patch input (*.patch.bytes)");
        var outputOpt = new Option<FileInfo>(["--output", "-o"], "Output patch binary path") { IsRequired = true };
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");

        var cmd = new Command("repatch", "Rebuild *.patch.bytes from canonical IR (*.ir.json) or a binary patch")
        {
            irOpt, patchOpt, outputOpt, targetOpt,
        };
        cmd.SetHandler((FileInfo? ir, FileInfo? patchFile, FileInfo output, string? target) =>
            setExit(CliProgram.Guard(() =>
            {
                if ((ir is null) == (patchFile is null))
                    throw new InvalidDataException("Specify exactly one of --ir and --patch.");
                using var source = target is null ? null : TargetResolver.OpenMetadata(target);
                PatchFile patch;
                OpCodeMap map;
                if (ir is not null)
                {
                    var document = PatchDocument.LoadJson(ir.FullName);
                    var errors = document.Validate();
                    if (errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
                    patch = document.ToPatchFile(out map);
                }
                else
                {
                    patch = PatchReader.ReadFile(patchFile!.FullName, source);
                    map = source?.TryGetOpCodeMap() ?? new OpCodeMap();
                }
                PatchWriter.WriteValidatedFile(output.FullName, patch, map);
                Console.WriteLine($"repatched {patch.Methods.Count} methods -> {output.FullName}");
                return 0;
            }, validationExitCode: 2)), irOpt, patchOpt, outputOpt, targetOpt);
        return cmd;
    }

    private static Command BuildValidate(Action<int> setExit)
    {
        var irArg = new Argument<FileInfo>("ir", "Canonical IR JSON file (*.ir.json)");
        var cmd = new Command("validate", "Validate IR structure, references, and instruction boundaries") { irArg };
        cmd.SetHandler((FileInfo input) =>
            setExit(CliProgram.Guard(() =>
            {
                var errors = PatchDocument.LoadJson(input.FullName).Validate();
                if (errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
                Console.WriteLine("ok");
                return 0;
            }, validationExitCode: 2)), irArg);
        return cmd;
    }

    private static Command BuildMerge(Action<int> setExit)
    {
        var patchesArg = new Argument<FileInfo[]>("patches", "Two or more compatible *.patch.bytes files to merge in order")
        {
            Arity = ArgumentArity.OneOrMore,
        };
        var outputOpt = new Option<FileInfo>(["--output", "-o"], "Output merged patch binary path") { IsRequired = true };
        var targetOpt = new Option<string?>("--target", "DummyDll directory, target/profile JSON, or prepared-profile.json");
        var dumpOpt = new Option<FileInfo?>("--dump", "Fallback Il2CppDumper dump.cs file");
        var opcodeOpt = new Option<FileInfo?>("--opcode-map", "Override Code enum opcode map file");
        var conflictOpt = new Option<string>("--on-conflict", () => "fail", "Fix conflict policy: fail | prefer-later");

        var cmd = new Command("merge", "Losslessly merge two or more compatible *.patch.bytes files")
        {
            patchesArg, outputOpt, targetOpt, dumpOpt, opcodeOpt, conflictOpt,
        };
        cmd.SetHandler((FileInfo[] patchFiles, FileInfo output, string? target, FileInfo? dump, FileInfo? opcodeMap, string onConflict) =>
            setExit(CliProgram.Guard(() =>
            {
                if (patchFiles.Length < 2)
                    throw new InvalidDataException("Provide at least two patch files to merge.");
                var policy = onConflict.ToLowerInvariant() switch
                {
                    "fail" => PatchMergeConflictPolicy.Fail,
                    "prefer-later" => PatchMergeConflictPolicy.PreferLater,
                    _ => throw new InvalidDataException($"Unknown --on-conflict policy '{onConflict}'; expected 'fail' or 'prefer-later'."),
                };

                var types = CreateMetadataSource(target, dump, Console.Error);
                using var metadataLifetime = types as IDisposable;
                if ((target is not null || dump is not null) && types is null) return 2;
                var map = ResolveOpcodeMap(opcodeMap, types, Console.Error, out var ok);
                if (!ok) return 2;
                if (map.IsEmpty)
                    throw new InvalidDataException("patch merge requires an opcode map (pass --target, --dump, or --opcode-map).");

                var loaded = new List<PatchFile>(patchFiles.Length);
                foreach (var file in patchFiles)
                {
                    if (!file.Exists) throw new FileNotFoundException("Patch file does not exist.", file.FullName);
                    loaded.Add(PatchReader.ReadFile(file.FullName, types));
                }

                var result = PatchMerger.Merge(loaded, map, new PatchMergeOptions { ConflictPolicy = policy });
                PatchWriter.WriteValidatedFile(output.FullName, result.Merged, map);
                Console.WriteLine(
                    $"merged {result.InputPatches} patches -> {output.FullName} " +
                    $"({result.Merged.FixList.Count} fixes, {result.Merged.Methods.Count} methods" +
                    (result.OverriddenFixes.Count > 0 ? $", {result.OverriddenFixes.Count} overridden" : "") + ")");
                return 0;
            }, validationExitCode: 2)), patchesArg, outputOpt, targetOpt, dumpOpt, opcodeOpt, conflictOpt);
        return cmd;
    }

    private static int RunInfo(FileInfo patchFile, string? target, FileInfo? dump, FileInfo? opcodeMapFile, bool json, FileInfo? output)
    {
        StreamWriter? fileWriter = null;
        TextWriter outWriter = Console.Out;
        TextWriter err = Console.Error;
        try
        {
            if (!patchFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {patchFile.FullName}"); return 2; }
            var types = CreateMetadataSource(target, dump, err);
            using var metadataLifetime = types as IDisposable;
            if ((target is not null || dump is not null) && types is null) return 2;
            var map = ResolveOpcodeMap(opcodeMapFile, types, err, out var ok);
            if (!ok) return 2;

            PatchFile p;
            try { p = PatchReader.ReadFile(patchFile.FullName, types); }
            catch (EndOfStreamException) { err.WriteLine("error: 读到文件尾之外——可能不是裸补丁或匿名类接口槽长度不符"); return 1; }
            catch (Exception e) { err.WriteLine($"error: 解析失败: {e.Message}"); return 1; }

            if (output is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output.FullName)) ?? ".");
                fileWriter = new StreamWriter(output.FullName, false, new UTF8Encoding(false));
                outWriter = fileWriter;
            }
            TextWriter metaWriter = json ? err : outWriter;
            if (types is not null)
            {
                metaWriter.WriteLine($"元数据源: {types.Describe()}{(types.SupportsTypedReferences ? "  [可转译]" : "  [仅解析/反汇编]")}");
                metaWriter.WriteLine();
            }
            PrintOpCodeValidation(map, metaWriter);
            if (json)
            {
                var payload = BuildInfoJson(p, map);
                outWriter.WriteLine(JsonSerializer.Serialize(payload, PrettyJson));
            }
            else
            {
                PrintSummary(p, map, types, outWriter);
            }
            PrintMetadataWarnings(types, metaWriter);
            outWriter.Flush();
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            err.WriteLine($"error: 写出失败: {error.Message}");
            return 1;
        }
        finally
        {
            fileWriter?.Dispose();
        }
    }

    private static int RunDisasm(FileInfo patchFile, string? target, FileInfo? dump, FileInfo? opcodeMapFile, string[] methods, FileInfo? output)
    {
        TextWriter err = Console.Error;
        if (!patchFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {patchFile.FullName}"); return 2; }
        var types = CreateMetadataSource(target, dump, err);
        using var metadataLifetime = types as IDisposable;
        if ((target is not null || dump is not null) && types is null) return 2;
        var map = ResolveOpcodeMap(opcodeMapFile, types, err, out var ok);
        if (!ok) return 2;

        PatchFile p;
        try { p = PatchReader.ReadFile(patchFile.FullName, types); }
        catch (EndOfStreamException) { err.WriteLine("error: 读到文件尾之外——可能不是裸补丁或匿名类接口槽长度不符"); return 1; }
        catch (Exception e) { err.WriteLine($"error: 解析失败: {e.Message}"); return 1; }

        if (!p.FullyParsed) err.WriteLine($"warn: 未完整解析到尾: {p.ParseNote}");
        else if (p.TrailingBytes != 0) err.WriteLine($"warn: 剩余 {p.TrailingBytes} 字节未消费——布局错位");
        if (!map.IsEmpty)
        {
            var v = map.Validate();
            if (!v.IsComplete) err.WriteLine($"warn: opcode 映射不完整: 缺失 {v.Missing.Count} 未知名 {v.Unknown.Count}");
        }

        string il;
        try
        {
            il = PatchTextAssembly.Disassemble(p, map, new DisassembleOptions
            {
                MethodPatterns = methods.Length > 0 ? methods : null,
            });
        }
        catch (InvalidDataException e)
        {
            err.WriteLine($"error: {e.Message}");
            return 2;
        }

        if (output is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output.FullName)) ?? ".");
                File.WriteAllText(output.FullName, il, new UTF8Encoding(false));
            }
            catch (Exception e) { err.WriteLine($"error: 写出失败: {e.Message}"); return 1; }
            Console.WriteLine($"disasm {p.Methods.Count(m => !m.IsEmpty)} methods -> {output.FullName}");
        }
        else
        {
            Console.Out.Write(il);
        }
        return 0;
    }

    private static int RunDecompile(FileInfo patchFile, string target, FileInfo? opcodeMapFile, FileInfo output)
    {
        TextWriter err = Console.Error;
        if (!patchFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {patchFile.FullName}"); return 2; }

        DummyDllSource types;
        try { types = TargetResolver.OpenMetadata(target); }
        catch (Exception e) { err.WriteLine($"error: 建立元数据源失败: {e.Message}"); return 2; }

        using var metadataLifetime = types;
        Console.WriteLine($"元数据源: {types.Describe()}  [可转译]");

        var map = ResolveOpcodeMap(opcodeMapFile, types, err, out var ok);
        if (!ok) return 2;
        if (map.IsEmpty) { err.WriteLine("error: decompile 需要 opcode 映射（从 DummyDll 自动提取失败可用 --opcode-map 覆盖）"); return 2; }
        PrintOpCodeValidation(map, Console.Out);

        PatchFile p;
        try { p = PatchReader.ReadFile(patchFile.FullName, types); }
        catch (EndOfStreamException) { err.WriteLine("error: 读到文件尾之外——可能不是裸补丁或匿名类接口槽长度不符"); return 1; }
        catch (Exception e) { err.WriteLine($"error: 解析失败: {e.Message}"); return 1; }

        var errors = PatchValidation.Validate(p, map);
        if (errors.Count != 0) { foreach (var error in errors) err.WriteLine("error: " + error); return 2; }
        PrintSummary(p, map, types, Console.Out);

        DecompileReport rep;
        try { rep = PatchDecompiler.Run(p, map, types); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            PrintMetadataWarnings(types, err);
            err.WriteLine("error: 无法恢复补丁语义: " + error.Message);
            return 2;
        }
        PrintMetadataWarnings(types, Console.Out);
        Console.WriteLine("\n═══ IL 转译 + 反编译 ═══");
        Console.WriteLine($"  修复列表方法: {rep.FixTranspiled}/{rep.FixMethods} 转译成功");
        Console.WriteLine($"  内部方法    : {rep.InternalTranspiled}/{rep.InternalMethods} 转译成功");
        Console.WriteLine($"  有降级点的方法: {rep.MethodsWithProblems}");
        if (rep.Problems.Count > 0)
        {
            var byKind = rep.Problems.Select(x => x.Contains(": ") ? x[..x.IndexOf(": ")] : x).GroupBy(k => k).OrderByDescending(g => g.Count());
            Console.WriteLine("  降级点分布:");
            foreach (var g in byKind) Console.WriteLine($"    {g.Count(),5}×  {g.Key}");
        }
        Console.WriteLine($"  内部桩签名推断: 参数 {rep.TypedParams}/{rep.TotalParams} 得到具体类型，返回 {rep.TypedRets}/{rep.TotalRets}");
        Console.WriteLine($"  孤立方法槽: {rep.OrphanMethods.Count} 个有方法体但无任何引用点" + (rep.OrphanMethods.Count > 0 ? $"  示例: {string.Join(", ", rep.OrphanMethods.Take(8).Select(i => $"method#{i}"))}" : ""));
        Console.WriteLine($"  外部方法解析: {rep.ExternResolved}/{rep.ExternTotal}" + (rep.ExternFailures.Count > 0 ? $"  未解析示例: {string.Join(", ", rep.ExternFailures.Take(5))}" : ""));
        if (rep.Storeys > 0)
            Console.WriteLine($"  闭包: 合成 {rep.Storeys} 个类型，绑定 {rep.BoundStoreyMethods} 个方法的 arg0，字段定型 {rep.TypedStoreyFields}/{rep.TotalStoreyFields}" + (rep.UntouchedStoreyFields > 0 ? $"（另有 {rep.UntouchedStoreyFields} 个字段无读写现场）" : ""));
        if (rep.Balance.Count > 0)
        {
            Console.WriteLine($"\n  ═══ 栈平衡自查 ═══");
            var byKind = rep.Balance.GroupBy(b => b.Kind).OrderByDescending(g => g.Count());
            foreach (var g in byKind) Console.WriteLine($"    {g.Count(),5}×  {g.Key}");
            Console.WriteLine($"    受影响方法: {rep.Balance.Select(b => b.Method).Distinct().Count()}");
            Console.WriteLine("\n  前 3 处失衡上下文:");
            foreach (var b in rep.Balance.Take(3))
            {
                Console.WriteLine($"    --- {b.Method} @IL_{b.Offset:x4}  [{b.Kind}] {b.Detail}");
                foreach (var c in b.Context) Console.WriteLine($"        {c}");
            }
        }
        if (rep.CSharp.Length > 0)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output.FullName)) ?? ".");
                File.WriteAllText(output.FullName, rep.CSharp);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                err.WriteLine($"error: 写出失败: {error.Message}");
                return 1;
            }
            Console.WriteLine($"  C# 已写出: {output.FullName} ({rep.CSharp.Length} 字符)");
        }
        return rep.CSharp.Length == 0 || rep.Problems.Count != 0 || rep.Balance.Count != 0 ? 2 : 0;
    }

    private static int RunExport(FileInfo patchFile, FileInfo output, FileInfo? opcodeMapFile, string? target, FileInfo? dump)
    {
        TextWriter err = Console.Error;
        if (!patchFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {patchFile.FullName}"); return 2; }
        var types = CreateMetadataSource(target, dump, err);
        using var metadataLifetime = types as IDisposable;
        if ((target is not null || dump is not null) && types is null) return 2;
        var map = ResolveOpcodeMap(opcodeMapFile, types, err, out var ok);
        if (!ok) return 2;
        PatchFile p;
        try { p = PatchReader.ReadFile(patchFile.FullName, types); }
        catch (EndOfStreamException) { err.WriteLine("error: 读到文件尾之外——可能不是裸补丁或匿名类接口槽长度不符"); return 1; }
        catch (Exception e) { err.WriteLine($"error: 解析失败: {e.Message}"); return 1; }
        var validation = PatchValidation.Validate(p, map);
        if (validation.Count != 0) { foreach (var error in validation) err.WriteLine("error: " + error); return 2; }
        var doc = PatchDocument.FromPatchFile(p, map);
        var errs = doc.Validate();
        if (errs.Count > 0) { foreach (var error in errs) err.WriteLine("error: " + error); return 2; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output.FullName)) ?? ".");
            doc.SaveJson(output.FullName);
        }
        catch (Exception e) { err.WriteLine($"error: 写出失败: {e.Message}"); return 1; }
        Console.WriteLine($"exported {p.Methods.Count} methods, {p.ExternTypes.Count} extern types -> {output.FullName}");
        return 0;
    }

    private static int RunDiff(FileInfo leftFile, FileInfo rightFile, string? target, FileInfo? dump, FileInfo? opcodeMapFile, bool json, FileInfo? output)
    {
        TextWriter err = Console.Error;
        if (!leftFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {leftFile.FullName}"); return 2; }
        if (!rightFile.Exists) { err.WriteLine($"error: 找不到补丁文件: {rightFile.FullName}"); return 2; }
        var types = CreateMetadataSource(target, dump, err);
        using var metadataLifetime = types as IDisposable;
        if ((target is not null || dump is not null) && types is null) return 2;
        var map = ResolveOpcodeMap(opcodeMapFile, types, err, out var ok);
        if (!ok) return 2;

        PatchFile left, right;
        try
        {
            left = PatchReader.ReadFile(leftFile.FullName, types);
            right = PatchReader.ReadFile(rightFile.FullName, types);
        }
        catch (EndOfStreamException) { err.WriteLine("error: 读到文件尾之外——可能不是裸补丁或匿名类接口槽长度不符"); return 1; }
        catch (Exception e) { err.WriteLine($"error: 解析失败: {e.Message}"); return 1; }

        var diff = PatchDiff.Compare(left, map, right, map, leftFile.Length, rightFile.Length);
        string text;
        if (json)
        {
            text = JsonSerializer.Serialize(diff, PrettyJson) + Environment.NewLine;
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("═══ IFix 补丁对比 ═══");
            sb.AppendLine($"  体积        : {diff.LeftBytes} -> {diff.RightBytes} ({diff.BytesDelta:+#;-#;0} bytes)");
            sb.AppendLine($"  magic       : 0x{diff.LeftMagic:X16} -> 0x{diff.RightMagic:X16}{(diff.MagicChanged ? " (变更)" : "")}");
            sb.AppendLine($"  非空方法    : {diff.LeftNonEmptyMethods} -> {diff.RightNonEmptyMethods} ({diff.RightNonEmptyMethods - diff.LeftNonEmptyMethods:+#;-#;0})");
            sb.AppendLine($"  修复列表    : +{diff.AddedFixes.Count} / -{diff.RemovedFixes.Count} / ~{diff.ChangedFixes.Count}");
            sb.AppendLine($"  新增类      : +{diff.AddedNewClasses.Count} / -{diff.RemovedNewClasses.Count}");
            sb.AppendLine($"  外部类型    : +{diff.AddedExternTypes.Count} / -{diff.RemovedExternTypes.Count}");
            sb.AppendLine($"  外部方法    : +{diff.AddedExternMethods.Count} / -{diff.RemovedExternMethods.Count}");
            sb.AppendLine($"  字符串常量  : +{diff.AddedStrings.Count} / -{diff.RemovedStrings.Count}");
            foreach (var f in diff.AddedFixes) sb.AppendLine($"  + fix: {f}");
            foreach (var f in diff.RemovedFixes) sb.AppendLine($"  - fix: {f}");
            foreach (var f in diff.ChangedFixes)
                sb.AppendLine($"  ~ fix: {f.Signature} (method#{f.LeftMethodId}->{f.RightMethodId}, code {f.LeftInstructions}->{f.RightInstructions}, eh {f.LeftHandlers}->{f.RightHandlers})");
            text = sb.ToString();
        }

        if (output is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output.FullName)) ?? ".");
                File.WriteAllText(output.FullName, text, new UTF8Encoding(false));
            }
            catch (Exception e) { err.WriteLine($"error: 写出失败: {e.Message}"); return 1; }
        }
        else
        {
            Console.Out.Write(text);
        }
        return 0;
    }

    private static void PrintOpCodeValidation(OpCodeMap map, TextWriter w)
    {
        if (map.IsEmpty) return;
        var v = map.Validate();
        w.WriteLine("═══ opcode 映射校验 ═══");
        w.WriteLine($"  规范名 {v.CanonicalCount} / 已映射 {v.MappedCount}  →  {(v.IsComplete ? "✔ 完整双射" : "⚠ 见下方问题")}");
        if (v.Missing.Count > 0) w.WriteLine($"  缺失 {v.Missing.Count} 个: {Preview(v.Missing)}");
        if (v.Unknown.Count > 0) w.WriteLine($"  未知名 {v.Unknown.Count} 个: {Preview(v.Unknown)}");
        foreach (var c in v.ValueConflicts) w.WriteLine($"  冲突: {c}");
        foreach (var c in v.NameConflicts) w.WriteLine($"  冲突: {c}");
        w.WriteLine();
    }

    private static string Preview(List<string> xs) => xs.Count <= 12 ? string.Join(", ", xs) : string.Join(", ", xs.Take(12)) + $" …(+{xs.Count - 12})";

    private static object BuildInfoJson(PatchFile p, OpCodeMap map)
    {
        var dis = new Disassembler(p, map);
        int nonEmpty = p.Methods.Count(m => !m.IsEmpty);
        return new
        {
            magic = $"0x{p.Magic:X}",
            magicDec = p.Magic,
            interfaceBridge = p.InterfaceBridgeType,
            wrapperManager = p.WrapperManagerType,
            idMapSuffix = p.IdMapSuffix,
            counts = new
            {
                externTypes = p.ExternTypes.Count,
                methods = p.Methods.Count,
                nonEmptyMethods = nonEmpty,
                externMethods = p.ExternMethods.Count,
                internStrings = p.InternStrings.Count,
                fields = p.Fields.Count,
                vmStaticFields = p.StaticFields.Count,
                anonStoreys = p.AnonStoreys.Count,
                newClasses = p.NewClasses.Count,
                fixList = p.FixList.Count,
            },
            fullyParsed = p.FullyParsed,
            trailingBytes = p.TrailingBytes,
            parseNote = p.ParseNote,
            opcodeMap = map.IsEmpty ? null : new { count = map.Count, validation = map.Validate().IsComplete ? "complete" : "incomplete" },
            fixList = p.FixList.Select(fx => new { methodId = fx.MethodId, sig = dis.FormatSig(fx.Method), decl = p.TypeName(fx.Method.DeclaringTypeId) }),
            newClasses = p.NewClasses,
            anonStoreys = p.AnonStoreys.Select((a, i) => new
            {
                index = i, fieldTypes = a.FieldTypes, ctorId = a.CtorId, ctorParams = a.CtorParamNum,
                interfaces = a.Interfaces.Select(itf => new { type = p.TypeName(itf.TypeId), methodIds = itf.MethodIds }),
                vtableSize = a.VTable.Count, vtable = a.VTable
            }),
            externTypes = p.ExternTypes,
            internStrings = p.InternStrings.Select((s, i) => new { index = i, value = s }),
        };
    }

    private static void PrintSummary(PatchFile p, OpCodeMap map, IMetadataSource? types, TextWriter w)
    {
        var dis = new Disassembler(p, map);
        int nonEmpty = p.Methods.Count(m => !m.IsEmpty);

        w.WriteLine("═══ IFix 补丁概览 ═══");
        w.WriteLine($"  magic (header)     : 0x{p.Magic:X}  ({p.Magic})");
        w.WriteLine($"  接口桥类型         : {Short(p.InterfaceBridgeType)}");
        w.WriteLine($"  Wrapper 管理器     : {Short(p.WrapperManagerType)}");
        w.WriteLine($"  IDMAP 后缀         : {p.IdMapSuffix}");
        w.WriteLine($"  外部类型           : {p.ExternTypes.Count}");
        w.WriteLine($"  方法槽 / 非空方法  : {p.Methods.Count} / {nonEmpty}");
        w.WriteLine($"  外部方法           : {p.ExternMethods.Count}");
        w.WriteLine($"  字符串常量         : {p.InternStrings.Count}");
        w.WriteLine($"  字段 / VM静态字段  : {p.Fields.Count} / {p.StaticFields.Count}");
        w.WriteLine($"  匿名类/闭包        : {p.AnonStoreys.Count}");
        w.WriteLine($"  新增类             : {p.NewClasses.Count}");
        w.WriteLine($"  opcode 映射        : {(map.IsEmpty ? "未提供（只显示数字）" : $"{map.Count} 项")}");
        w.WriteLine($"  完整解析到尾       : {(p.FullyParsed ? "是" : "否")}" + $"{(p.FullyParsed ? $"（剩余 {p.TrailingBytes} 字节{(p.TrailingBytes == 0 ? " ✔ 对齐无误" : " ⚠ 错位")}）" : "")}");
        if (p.ParseNote != null) w.WriteLine($"  说明               : {p.ParseNote}");

        w.WriteLine("\n═══ 修复列表（补丁替换了哪些原始方法） ═══");
        if (p.FixList.Count == 0) w.WriteLine("  （空）");
        foreach (var fx in p.FixList)
            w.WriteLine($"  method#{fx.MethodId,-4} ← {dis.FormatSig(fx.Method)}");

        if (p.NewClasses.Count > 0)
        {
            w.WriteLine("\n═══ 新增类 ═══");
            foreach (var c in p.NewClasses) w.WriteLine($"  {Short(c)}");
        }

        if (p.AnonStoreys.Count > 0)
        {
            w.WriteLine("\n═══ 匿名类/闭包（storeyField[k] 的寻址依据） ═══");
            for (int i = 0; i < p.AnonStoreys.Count; i++)
            {
                var a = p.AnonStoreys[i];
                var fields = a.FieldTypes.Select((enc, k) => $"f{k}:{FieldEnc(p, enc)}");
                w.WriteLine($"  storey#{i,-2} 字段 {a.FieldTypes.Count}  ctor=method#{a.CtorId}({a.CtorParamNum} 参)  [{string.Join(", ", fields)}]");
                foreach (var itf in a.Interfaces)
                    w.WriteLine($"            实现 {DumpCsIndex.NormalizeAqn(p.TypeName(itf.TypeId))} → [{string.Join(", ", itf.MethodIds.Select(m => $"method#{m}"))}]");
                var vt = a.VTable.Select((m, s) => (Slot: s, M: m)).Where(x => x.M >= 0).Select(x => $"[{x.Slot}]=method#{x.M}").ToList();
                if (a.VTable.Count > 0)
                    w.WriteLine($"            vtable {a.VTable.Count} 槽" + (vt.Count > 0 ? $"，已 override {vt.Count}: {string.Join(", ", vt)}" : "，无 override"));
            }
        }

        var uses = map.IsEmpty ? null : dis.CountStringUses();
        w.WriteLine($"\n═══ 字符串常量（Ldstr 的 str#N 对照） ═══");
        if (uses == null)
        {
            w.WriteLine($"  {p.InternStrings.Count} 条（未提供 opcode 映射，认不出 Ldstr，故不统计用量）");
        }
        else
        {
            int refd = uses.Count(u => u > 0);
            w.WriteLine($"  {p.InternStrings.Count} 条，被引用 {uses.Sum()} 次" + (refd < p.InternStrings.Count ? $"；{p.InternStrings.Count - refd} 条未被任何 Ldstr 引用" : ""));
        }
        for (int i = 0; i < p.InternStrings.Count; i++)
            w.WriteLine($"  str#{i,-3} {(uses == null ? "   " : uses[i] == 0 ? "  -" : $"×{uses[i],3}")}  \"{Disassembler.Escape(p.InternStrings[i])}\"");

        static string FieldEnc(PatchFile p, int enc) => enc switch
        {
            0 => "基元",
            -2 => "引用",
            _ => enc > 0 ? Short(p.TypeName(enc - 1)) : $"?{enc}",
        };

        if (types != null)
        {
            int ok = 0, ambig = 0, miss = 0;
            var missing = new List<string>();
            void Probe(int declTypeId, string name, int paramCount)
            {
                var aqn = declTypeId >= 0 && declTypeId < p.ExternTypes.Count ? p.ExternTypes[declTypeId] : null;
                bool am = false;
                if (aqn != null && types!.TryGetReturnType(aqn, name, paramCount, out _, out am)) ok++;
                else if (am) ambig++;
                else { miss++; if (missing.Count < 8) missing.Add($"{(aqn == null ? "?" : DumpCsIndex.NormalizeAqn(aqn))}::{name}/{paramCount}"); }
            }
            foreach (var em in p.ExternMethods) Probe(em.DeclaringTypeId, em.Name, em.Params.Count);
            foreach (var fx in p.FixList) Probe(fx.Method.DeclaringTypeId, fx.Method.Name, fx.Method.Params.Count);
            int total = p.ExternMethods.Count + p.FixList.Count;
            w.WriteLine("\n═══ 返回类型解析率（预检，只按「名字 + 参数个数」探测） ═══");
            w.WriteLine($"  待解析 {total}：确定 {ok}，重载歧义 {ambig}，未找到 {miss}  →  {(total == 0 ? 0 : 100.0 * ok / total):F1}%");
            if (ambig > 0) w.WriteLine("  歧义仅指本探针的口径：转译会按补丁存的参数类型选重载，实际解析率见下方转译报告。");
            if (missing.Count > 0) w.WriteLine($"  未找到示例: {string.Join(", ", missing)}");
        }
    }

    private static void PrintMetadataWarnings(IMetadataSource? source, TextWriter writer)
    {
        if (source is DummyDllSource dummy)
            foreach (var warning in dummy.Warnings) writer.WriteLine($"  ⚠ {warning}");
    }

    private static string Short(string aqn)
    {
        int comma = aqn.IndexOf(',');
        return comma > 0 ? aqn[..comma] : aqn;
    }
}
