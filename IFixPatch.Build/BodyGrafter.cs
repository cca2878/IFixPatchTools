using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build;

public sealed partial class BodyGrafter
{
    /// <summary>本次 graft 搬运的 helper。Graft 之后才有值。</summary>
    public IReadOnlyList<GraftHelperReport> Helpers { get; private set; } = [];

    /// <summary>本次 graft 用到的闭合泛型实例及其存在性证据。Graft 之后才有值。</summary>
    public IReadOnlyList<GenericInstanceReport> GenericInstances { get; private set; } = [];

    /// <summary>规模度量。Graft 之后才有值。</summary>
    public PatchSizeReport Size { get; private set; } = new();

    /// <summary>规模检查结果。Graft 之后才有值。</summary>
    public IReadOnlyList<BuildDiagnostic> Diagnostics { get; private set; } = [];

    /// <summary>当前正在处理的实现方法/指令，用于给报错补上源码位置。</summary>
    private readonly SourceLocator _locator = new();
    public bool HasTypeGraph { get; private set; }
    public List<string> NewTypes { get; private set; } = [];
    public List<string> AddedFields { get; private set; } = [];
    public List<string> AddedProperties { get; private set; } = [];

    public List<GraftBindingReport> Graft(
        PreparedProfile prepared,
        PatchManifest manifest,
        string implementationAssemblyPath,
        string outputAssemblyPath,
        string processConfigPath) =>
        Graft(prepared, manifest, implementationAssemblyPath, [], outputAssemblyPath, processConfigPath);

    public List<GraftBindingReport> Graft(
        PreparedProfile prepared,
        PatchManifest manifest,
        string implementationAssemblyPath,
        IReadOnlyList<string> companionAssemblyPaths,
        string outputAssemblyPath,
        string processConfigPath)
    {
        if (manifest.Patches.Count == 0 &&
            (string.IsNullOrWhiteSpace(prepared.CleanAssemblyPath) || !File.Exists(implementationAssemblyPath)))
            throw new InvalidDataException("Patch manifest has no patch bindings.");

        outputAssemblyPath = Path.GetFullPath(outputAssemblyPath);
        processConfigPath = Path.GetFullPath(processConfigPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputAssemblyPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(processConfigPath)!);

        using var targetAssembly = CecilModel.ReadAssembly(prepared.CleanAssemblyPath, prepared.ReferenceDirectories);
        // 带 portable pdb 读，只为让 graft 失败能报出 PatchImpl.cs:123 这样的源码位置；
        // 符号缺失会自动降级，不影响 graft 结果。
        using var implSet = CecilModel.ReadImplementationAssemblies(
            implementationAssemblyPath,
            companionAssemblyPaths,
            prepared.ReferenceDirectories.Prepend(Path.GetDirectoryName(prepared.CompileReferenceAssemblyPath)!),
            readSymbols: true);
        foreach (var owned in implSet.All)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(owned.Name.Name, prepared.TargetAssemblyName))
                throw new InvalidDataException("Implementation assembly name must differ from the target assembly name: " + owned.Name.Name);
        }

        var catalog = BuildJson.Load<AssemblyCatalog>(prepared.CatalogPath);
        var idMap = catalog.IdMap.ToDictionary(entry => entry.Field, StringComparer.Ordinal);
        var layout = InjectionLayout.Load(prepared);

        var targetModule = targetAssembly.MainModule;
        foreach (var mod in implSet.Modules)
        {
            FrameworkTypeRelocations.ForTarget(mod, targetModule);
            RvaArrayLowering.LowerModule(mod);
        }

        var mapper = new ReferenceMapper(targetModule, implSet.OwnedAssemblyNames, _locator, layout.BaseProxyMethods);

        // 先合并特性发现和 manifest 显式绑定，再解析入口与发现 helper。
        var discovered = PatchAnnotationReader.Discover(implSet, targetModule);
        var effectiveTypeBindings = new Dictionary<string, string>(manifest.TypeBindings, StringComparer.Ordinal);
        foreach (var (implType, targetType) in discovered.TypeBindings)
        {
            if (effectiveTypeBindings.TryGetValue(implType, out var existing) && existing != targetType)
                throw new InvalidDataException(
                    $"Conflicting type binding for {implType}: manifest '{existing}' vs [PatchExtension] '{targetType}'.");
            effectiveTypeBindings[implType] = targetType;
        }

        var entries = new List<(MethodDefinition Target, MethodDefinition Implementation, PatchBinding Binding)>();
        var entryIndexByTarget = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var binding in manifest.Patches)
        {
            var target = targetModule.FindMethod(binding.Target);
            if (entryIndexByTarget.ContainsKey(target.FullName))
                throw new InvalidDataException($"Duplicate patch binding target: {target.FullName}");
            var implementation = implSet.FindMethod(binding.Implementation);
            ValidateAbi(target, implementation);
            entryIndexByTarget[target.FullName] = entries.Count;
            entries.Add((target, implementation, binding));
        }
        foreach (var attrEntry in discovered.Bindings)
        {
            if (entryIndexByTarget.TryGetValue(attrEntry.Target.FullName, out var existingIndex))
            {
                var existing = entries[existingIndex];
                if (existing.Implementation == attrEntry.Implementation)
                {
                    if (existing.Binding.ExpectedSlot is { } es &&
                        attrEntry.Binding.ExpectedSlot is { } attrSlot &&
                        es != attrSlot)
                        throw new InvalidDataException(
                            $"Conflicting ExpectedSlot for {attrEntry.Target.FullName}: manifest {es} vs attribute {attrSlot}.");
                    if (existing.Binding.ExpectedSlot is null && attrEntry.Binding.ExpectedSlot is not null)
                        entries[existingIndex] = (existing.Target, existing.Implementation, new PatchBinding
                        {
                            Target = existing.Binding.Target,
                            Implementation = existing.Binding.Implementation,
                            ExpectedSlot = attrEntry.Binding.ExpectedSlot,
                        });
                    continue;
                }
                throw new InvalidDataException($"Duplicate patch binding target: {attrEntry.Target.FullName}");
            }
            ValidateAbi(attrEntry.Target, attrEntry.Implementation);
            entryIndexByTarget[attrEntry.Target.FullName] = entries.Count;
            entries.Add((attrEntry.Target, attrEntry.Implementation, attrEntry.Binding));
        }
        if (entries.Count == 0)
            throw new InvalidDataException("Patch manifest has no patch bindings.");

        var entryPairs = entries.Select(entry => (entry.Target, entry.Implementation)).ToList();
        GenericHelperMonomorphizer.Monomorphize(
            implSet.Modules,
            entries.Select(entry => entry.Implementation),
            effectiveTypeBindings);

        var entrySet = entries.Select(entry => entry.Implementation).ToHashSet();
        var helperMethods = new List<MethodDefinition>();
        var helperReports = new List<GraftHelperReport>();
        List<MethodDefinition> helperOrder;
        Dictionary<MethodDefinition, List<MethodDefinition>> calls;
        ImplementationGraph? graph = null;
        NewTypes = [];
        AddedFields = [];
        AddedProperties = [];
        HasTypeGraph = NeedsGraph(entries.Select(entry => entry.Implementation), implSet.OwnedAssemblyNames) || effectiveTypeBindings.Count != 0;
        if (HasTypeGraph)
        {
            graph = new ImplementationGraph(this, mapper, prepared, effectiveTypeBindings, implSet, targetModule, entryPairs);
            graph.Build();
            helperOrder = graph.Methods.Keys.Where(method => !entrySet.Contains(method) && method.HasBody).ToList();
            helperMethods.AddRange(helperOrder.Select(method => graph.Methods[method]));
            calls = graph.Calls;
            for (var index = 0; index < helperOrder.Count; index++)
            {
                var source = helperOrder[index]; var target = helperMethods[index];
                helperReports.Add(new GraftHelperReport
                {
                    Implementation = source.FullName,
                    Grafted = target.FullName,
                    SourceInstructionCount = source.Body.Instructions.Count,
                    ResultInstructionCount = target.Body.Instructions.Count,
                    LocalCount = target.Body.Variables.Count,
                    MaxStackSize = target.Body.MaxStackSize,
                    ExceptionHandlerCount = target.Body.ExceptionHandlers.Count
                });
            }
            NewTypes = graph.NewTypes.Select(type => type.FullName).ToList();
            AddedFields = graph.NewFields.Select(field => field.FullName).ToList();
            AddedProperties = graph.NewProperties.Select(property => property.FullName).ToList();
        }
        else
        {
            helperOrder = DiscoverHelpers(entries.Select(entry => entry.Implementation), entrySet, implSet.OwnedAssemblyNames, out calls);
            if (helperOrder.Count != 0)
            {
                var host = CreateHelperHost(targetModule, manifest.AssemblyName);
                var usedNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var helper in helperOrder)
                {
                    _locator.Enter(helper);
                    var name = UniqueHelperName(helper, implSet.Primary.MainModule, usedNames);
                    var grafted = new MethodDefinition(
                        name,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                        mapper.MapType(helper.ReturnType));
                    foreach (var parameter in helper.Parameters)
                    {
                        grafted.Parameters.Add(new ParameterDefinition(
                            parameter.Name,
                            parameter.Attributes,
                            mapper.MapType(parameter.ParameterType)));
                    }
                    host.Methods.Add(grafted);
                    mapper.RegisterHelper(helper, grafted);
                    helperMethods.Add(grafted);
                    helperReports.Add(new GraftHelperReport
                    {
                        Implementation = helper.FullName,
                        Grafted = grafted.FullName,
                        SourceInstructionCount = helper.Body.Instructions.Count,
                    });
                }

                for (var i = 0; i < helperOrder.Count; i++)
                {
                    CloneBody(mapper, helperOrder[i], helperMethods[i]);
                    helperReports[i].ResultInstructionCount = helperMethods[i].Body.Instructions.Count;
                    helperReports[i].LocalCount = helperMethods[i].Body.Variables.Count;
                    helperReports[i].MaxStackSize = helperMethods[i].Body.MaxStackSize;
                    helperReports[i].ExceptionHandlerCount = helperMethods[i].Body.ExceptionHandlers.Count;
                }
            }
        }

        var reports = new List<GraftBindingReport>();
        var patchedMethods = new List<MethodDefinition>();
        var seenSlots = new Dictionary<int, string>();
        foreach (var (target, implementation, binding) in entries)
        {
            CloneBody(mapper, implementation, target);
            var idTag = CecilModel.ReadIdTag(target) ?? 0;
            var idMapField = target.DeclaringType.FullName.Replace('.', '-').Replace('/', '-') + "-" + target.Name + idTag;
            if (!idMap.TryGetValue(idMapField, out var nativeMapping))
                throw new InvalidDataException(
                    $"Unable to resolve native IFix IDMAP slot for {target.FullName}: expected field {idMapField}.");
            if (binding.ExpectedSlot is { } expectedSlot && nativeMapping.Slot != expectedSlot)
                throw new InvalidDataException(
                    $"Native IFix IDMAP slot mismatch for {target.FullName}: expected {expectedSlot}, resolved {nativeMapping.Slot} ({idMapField}).");
            if (!seenSlots.TryAdd(nativeMapping.Slot, target.FullName))
                throw new InvalidDataException(
                    $"Duplicate native IFix IDMAP slot {nativeMapping.Slot}: shared by {seenSlots[nativeMapping.Slot]} and {target.FullName}.");
            patchedMethods.Add(target);
            reports.Add(new GraftBindingReport
            {
                Target = target.FullName,
                Implementation = implementation.FullName,
                IdTag = idTag,
                NativeIdMapField = idMapField,
                NativeIdMapType = nativeMapping.DeclaringType,
                NativeSlot = nativeMapping.Slot,
                SourceInstructionCount = implementation.Body.Instructions.Count,
                ResultInstructionCount = target.Body.Instructions.Count,
                LocalCount = target.Body.Variables.Count,
                MaxStackSize = target.Body.MaxStackSize,
                ExceptionHandlerCount = target.Body.ExceptionHandlers.Count,
            });
        }

        Helpers = helperReports;
        GenericInstances = ProbeGenericInstances(targetModule, mapper.GenericInstances);

        var diagnostics = new List<BuildDiagnostic>(mapper.AmbiguityDiagnostics);
        CheckExceptionHandlerHazards(
            entries.Select(entry => (entry.Target.FullName, entry.Implementation))
                .Concat(helperOrder.Zip(helperMethods).Select(pair => (pair.Second.FullName, pair.First))),
            diagnostics);
        // 未找到元数据引用时只警告：DummyDll 没有原始方法体，无法据此判断实例不存在。
        foreach (var instance in GenericInstances.Where(entry => !entry.Proven))
            diagnostics.Add(new BuildDiagnostic
            {
                Severity = "warn",
                Rule = "generic-instance",
                Method = instance.Instance,
                Message = "Not found in the target assembly's metadata signatures; separately confirm " +
                          "the required AOT implementation in the target runtime.",
            });

        Size = PatchSizeAnalyzer.Analyze(
            [.. entries.Select(entry => new GraftedMethod(entry.Target.FullName, entry.Implementation, entry.Target))],
            helperOrder.Zip(helperMethods).ToDictionary(pair => pair.First, pair => pair.Second),
            calls,
            manifest.Limits,
            diagnostics);
        if (graph is not null)
        {
            Size.ChainBounded = false;
            diagnostics.Add(new BuildDiagnostic
            {
                Severity = "warn",
                Rule = "type-graph-callgraph",
                Message = "Stack estimates cover direct calls. Virtual dispatch, delegate callbacks, initializers and iterator resumptions require separate runtime validation.",
            });
        }
        Diagnostics = diagnostics;
        targetAssembly.Write(outputAssemblyPath);
        ProcessConfigWriter.Write(processConfigPath, patchedMethods, helperMethods, graph?.NewFields, graph?.NewProperties, graph?.NewTypes);
        return reports;
    }

    private void CheckExceptionHandlerHazards(
        IEnumerable<(string Label, MethodDefinition Implementation)> methods,
        List<BuildDiagnostic> diagnostics)
    {
        foreach (var (label, implementation) in methods)
        {
            if (!implementation.HasBody)
                continue;
            var instructions = implementation.Body.Instructions;
            _locator.Enter(implementation);
            var reportedOpcodes = new HashSet<Code>();
            foreach (var instruction in instructions)
            {
                if (UnsupportedCilOpcodes.Contains(instruction.OpCode.Code) && reportedOpcodes.Add(instruction.OpCode.Code))
                {
                    _locator.At(instruction);
                    diagnostics.Add(new BuildDiagnostic
                    {
                        Severity = "fail",
                        Rule = "vm-unsupported-opcode",
                        Method = label,
                        Message = _locator.Decorate(
                            $"Instruction '{instruction.OpCode.Name}' is not implemented by upstream IFix VirtualMachine.Execute."),
                    });
                }
            }
            if (implementation.Body.ExceptionHandlers.Count == 0)
                continue;
            var indexOf = new Dictionary<Instruction, int>(instructions.Count);
            for (var i = 0; i < instructions.Count; i++)
                indexOf[instructions[i]] = i;

            int Index(Instruction? instruction, bool end) =>
                instruction is null ? (end ? instructions.Count : -1) : indexOf.GetValueOrDefault(instruction, -1);

            var handlers = implementation.Body.ExceptionHandlers;
            for (var i = 0; i < handlers.Count; i++)
            {
                var handler = handlers[i];
                if (handler.HandlerType is ExceptionHandlerType.Filter or ExceptionHandlerType.Fault)
                {
                    _locator.At(handler.HandlerStart ?? handler.FilterStart ?? handler.TryStart);
                    diagnostics.Add(new BuildDiagnostic
                    {
                        Severity = "fail",
                        Rule = "vm-eh-kind",
                        Method = label,
                        Message = _locator.Decorate(
                            $"Exception handler #{i} uses {handler.HandlerType}, which is not executed by the IFix VM."),
                    });
                }
            }

            for (var outerIndex = 0; outerIndex < handlers.Count; outerIndex++)
            {
                var outer = handlers[outerIndex];
                if (outer.HandlerType != ExceptionHandlerType.Finally) continue;
                var outerStart = Index(outer.HandlerStart, false);
                var outerEnd = Index(outer.HandlerEnd, true);
                if (outerStart < 0 || outerEnd < 0) continue;

                for (var innerIndex = 0; innerIndex < handlers.Count; innerIndex++)
                {
                    if (innerIndex == outerIndex) continue;
                    var inner = handlers[innerIndex];
                    if (inner.HandlerType != ExceptionHandlerType.Finally) continue;
                    var innerTryStart = Index(inner.TryStart, false);
                    var innerTryEnd = Index(inner.TryEnd, true);
                    if (outerStart <= innerTryStart && innerTryStart < innerTryEnd && innerTryEnd <= outerEnd)
                    {
                        _locator.At(inner.TryStart);
                        diagnostics.Add(new BuildDiagnostic
                        {
                            Severity = "fail",
                            Rule = "vm-nested-finally",
                            Method = label,
                            Message = _locator.Decorate(
                                $"finally handler #{innerIndex} try region lies inside finally handler #{outerIndex}; " +
                                "the IFix VM uses a single leavePoint per frame, so inner Leave/Endfinally corrupts " +
                                "the outer continuation. Move the inner protected block into a separate helper method."),
                        });
                    }
                }
            }
        }
    }

    private static readonly HashSet<Code> UnsupportedCilOpcodes =
    [
        Code.Jmp, Code.Cpobj, Code.Conv_Ovf_U_Un, Code.Refanyval, Code.Ckfinite,
        Code.Sub_Ovf, Code.Sub_Ovf_Un, Code.Arglist, Code.Localloc, Code.Endfilter,
        Code.Cpblk, Code.Initblk,
    ];

    private static List<GenericInstanceReport> ProbeGenericInstances(
        ModuleDefinition targetModule, IReadOnlyCollection<string> instances)
    {
        if (instances.Count == 0)
            return [];
        var evidence = GenericInstanceProbe.ScanMetadata(targetModule);
        return
        [
            .. instances.Order(StringComparer.Ordinal).Select(instance => new GenericInstanceReport
            {
                Instance = instance,
                Proven = evidence.ContainsKey(instance),
                ProvenBy = evidence.GetValueOrDefault(instance),
            })
        ];
    }

    /// <summary>
    /// 从入口实现出发，传递闭包地收集实现程序集内被调用、且自身不是入口的方法。
    /// 返回顺序保证被调用者排在调用者之前，方便逐个 graft（顺序本身对结果无影响，只是可读）。
    /// </summary>
    private List<MethodDefinition> DiscoverHelpers(
        IEnumerable<MethodDefinition> entries,
        IReadOnlySet<MethodDefinition> entrySet,
        IReadOnlySet<string> ownedAssemblyNames,
        out Dictionary<MethodDefinition, List<MethodDefinition>> calls)
    {
        var discovered = new List<MethodDefinition>();
        var seen = new HashSet<MethodDefinition>();
        // 调用边要记全，不能只记首次发现的那条：规模检查要沿调用图求最深链，
        // 少一条边就会低估共用求值栈的占用。
        calls = [];
        var queue = new Queue<MethodDefinition>(entries);
        while (queue.Count != 0)
        {
            var current = queue.Dequeue();
            if (!current.HasBody)
                continue;
            _locator.Enter(current);
            foreach (var instruction in current.Body.Instructions)
            {
                _locator.At(instruction);
                if (instruction.Operand is not MethodReference reference)
                    continue;
                if (AssemblyNameOf(reference.DeclaringType.Scope) is not { } scopeName ||
                    !ownedAssemblyNames.Contains(scopeName))
                    continue;

                if (reference.Resolve() is not { } callee)
                    throw new InvalidDataException(_locator.Decorate(
                        $"Unable to resolve implementation-owned call {reference.FullName} in {current.FullName}."));
                if (entrySet.Contains(callee))
                    throw new NotSupportedException(_locator.Decorate(
                        $"{current.FullName} calls another patch entry point {callee.FullName}; " +
                        "call the game's own method instead."));

                var edges = calls.TryGetValue(current, out var existing) ? existing : calls[current] = [];
                if (!edges.Contains(callee))
                    edges.Add(callee);

                if (!seen.Add(callee))
                    continue;

                if (!callee.IsStatic)
                    throw new NotSupportedException(_locator.Decorate(
                        $"Implementation helper must be static: {callee.FullName}"));
                if (callee.IsConstructor)
                    throw new NotSupportedException(_locator.Decorate(
                        $"Implementation-owned constructors are not supported: {callee.FullName}"));
                if (callee.HasGenericParameters || callee.DeclaringType.HasGenericParameters)
                    throw new NotSupportedException(_locator.Decorate(
                        $"Generic implementation helpers are not supported: {callee.FullName}"));
                if (!callee.HasBody)
                    throw new NotSupportedException(_locator.Decorate(
                        $"Implementation helper has no body: {callee.FullName}"));

                queue.Enqueue(callee);
                discovered.Add(callee);
            }
        }
        discovered.Reverse();
        return discovered;
    }

    /// <summary>
    /// helper 必须作为 MethodDefinition 真实存在于 grafted assembly 里——上游
    /// <c>PatchGenerateConfigure</c> 是遍历该程序集去匹配 new methods 段的。
    /// 该类型只是编译输入，不会随包下发。命名空间避开 "IFix"，否则会被 CodeTranslator 的类型枚举过滤掉。
    /// </summary>
    private static TypeDefinition CreateHelperHost(ModuleDefinition targetModule, string assemblyName)
    {
        var name = Sanitize(assemblyName) + "Helpers";
        var host = new TypeDefinition(
            "IFixPatch.Generated",
            name,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
            targetModule.TypeSystem.Object);
        if (targetModule.Types.Any(type => type.FullName == host.FullName))
            throw new InvalidDataException($"Helper host type already exists in the target assembly: {host.FullName}");
        targetModule.Types.Add(host);
        return host;
    }

    private static string UniqueHelperName(MethodDefinition helper, ModuleDefinition primaryModule, HashSet<string> used)
    {
        var prefix = helper.Module == primaryModule
            ? ""
            : Sanitize(helper.Module.Assembly.Name.Name) + "__";
        var baseName = prefix + Sanitize(helper.DeclaringType.FullName) + "__" + Sanitize(helper.Name);
        var name = baseName;
        var index = 1;
        while (!used.Add(name))
            name = baseName + "_" + index++.ToString();
        return name;
    }

    private static string Sanitize(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        return builder.ToString();
    }

    private static string? AssemblyNameOf(IMetadataScope scope) => scope switch
    {
        AssemblyNameReference assembly => assembly.Name,
        ModuleDefinition module => module.Assembly.Name.Name,
        ModuleReference module => Path.GetFileNameWithoutExtension(module.Name),
        _ => null,
    };

    private void ValidateAbi(MethodDefinition target, MethodDefinition implementation)
    {
        _locator.Enter(implementation);
        if (!implementation.IsStatic)
            throw new InvalidDataException(_locator.Decorate($"Implementation must be static: {implementation.FullName}"));
        if (!target.HasBody || !implementation.HasBody)
            throw new InvalidDataException(_locator.Decorate("Target and implementation must both have method bodies."));
        if (target.HasGenericParameters || implementation.HasGenericParameters ||
            target.DeclaringType.HasGenericParameters || implementation.DeclaringType.HasGenericParameters)
            throw new NotSupportedException(_locator.Decorate(
                "Generic targets and implementations are not supported."));
        if (!SameType(target.ReturnType, implementation.ReturnType))
            throw new InvalidDataException(_locator.Decorate(
                $"Return type mismatch: target {target.ReturnType.FullName}, implementation {implementation.ReturnType.FullName}"));

        var expectedCount = target.Parameters.Count + (target.HasThis ? 1 : 0);
        if (implementation.Parameters.Count != expectedCount)
            throw new InvalidDataException(_locator.Decorate(
                $"Parameter count mismatch for {target.FullName}: expected {expectedCount}, got {implementation.Parameters.Count}."));

        var offset = 0;
        if (target.HasThis)
        {
            var self = implementation.Parameters[0].ParameterType;
            TypeReference expectedSelf = target.DeclaringType.IsValueType
                ? new ByReferenceType(target.DeclaringType)
                : target.DeclaringType;
            if (!SameType(expectedSelf, self))
                throw new InvalidDataException(_locator.Decorate(
                    $"Explicit self mismatch: expected {expectedSelf.FullName}, got {self.FullName}."));
            offset = 1;
        }

        for (var i = 0; i < target.Parameters.Count; i++)
        {
            var targetParameter = target.Parameters[i];
            var implementationParameter = implementation.Parameters[i + offset];
            if (!SameType(targetParameter.ParameterType, implementationParameter.ParameterType) ||
                targetParameter.IsOut != implementationParameter.IsOut ||
                targetParameter.IsIn != implementationParameter.IsIn)
            {
                throw new InvalidDataException(_locator.Decorate(
                    $"Parameter {i} mismatch: target {Describe(targetParameter)}, implementation {Describe(implementationParameter)}."));
            }
        }
    }

    private static string Describe(ParameterDefinition parameter) =>
        $"{(parameter.IsOut ? "out " : parameter.IsIn ? "in " : "")}{parameter.ParameterType.FullName}";

    private static bool SameType(TypeReference left, TypeReference right) =>
        ReferenceMapper.SameSignatureType(left, right);

    internal static bool SameSignatureType(TypeReference left, TypeReference right) =>
        ReferenceMapper.SameSignatureType(left, right);

    private void CloneBody(
        ReferenceMapper mapper,
        MethodDefinition implementation,
        MethodDefinition target)
    {
        _locator.Enter(implementation);
        var sourceBody = implementation.Body;
        var targetBody = new MethodBody(target)
        {
            InitLocals = sourceBody.InitLocals,
            MaxStackSize = sourceBody.MaxStackSize,
        };
        target.Body = targetBody;

        var variableMap = new Dictionary<VariableDefinition, VariableDefinition>();
        foreach (var variable in sourceBody.Variables)
        {
            var clone = new VariableDefinition(mapper.MapType(variable.VariableType));
            targetBody.Variables.Add(clone);
            variableMap.Add(variable, clone);
        }

        var instructionMap = new Dictionary<Instruction, Instruction>();
        foreach (var source in sourceBody.Instructions)
        {
            var clone = Instruction.Create(OpCodes.Nop);
            targetBody.Instructions.Add(clone);
            instructionMap.Add(source, clone);
        }

        foreach (var source in sourceBody.Instructions)
        {
            var clone = instructionMap[source];
            clone.OpCode = source.OpCode;
            _locator.At(source);
            clone.Operand = MapOperand(source.Operand, target, mapper, variableMap, instructionMap);
        }

        _locator.At(null);
        foreach (var source in sourceBody.ExceptionHandlers)
        {
            targetBody.ExceptionHandlers.Add(new ExceptionHandler(source.HandlerType)
            {
                CatchType = source.CatchType is null ? null : mapper.MapType(source.CatchType),
                TryStart = MapInstruction(source.TryStart, instructionMap),
                TryEnd = MapInstruction(source.TryEnd, instructionMap),
                HandlerStart = MapInstruction(source.HandlerStart, instructionMap),
                HandlerEnd = MapInstruction(source.HandlerEnd, instructionMap),
                FilterStart = MapInstruction(source.FilterStart, instructionMap),
            });
        }
    }

    private object? MapOperand(
        object? operand,
        MethodDefinition target,
        ReferenceMapper mapper,
        IReadOnlyDictionary<VariableDefinition, VariableDefinition> variables,
        IReadOnlyDictionary<Instruction, Instruction> instructions) => operand switch
        {
            null => null,
            Instruction instruction => instructions[instruction],
            Instruction[] targets => targets.Select(i => instructions[i]).ToArray(),
            VariableDefinition variable => variables[variable],
            ParameterDefinition parameter => MapParameter(target, parameter),
            TypeReference type => mapper.MapType(type),
            MethodReference method => mapper.MapMethod(method),
            FieldReference field => mapper.MapField(field),
            CallSite => throw new NotSupportedException(_locator.Decorate("calli/CallSite operands are not supported.")),
            string or sbyte or byte or short or ushort or int or uint or long or ulong or float or double => operand,
            _ => throw new NotSupportedException(_locator.Decorate($"Unsupported IL operand {operand.GetType().FullName}: {operand}")),
        };

    private static ParameterDefinition MapParameter(MethodDefinition target, ParameterDefinition source)
    {
        var logicalIndex = source.Index;
        if (!target.HasThis)
            return target.Parameters[logicalIndex];
        if (source.Method.HasThis) return logicalIndex < 0 ? target.Body.ThisParameter : target.Parameters[logicalIndex];
        if (logicalIndex == 0)
            return target.Body.ThisParameter;
        return target.Parameters[logicalIndex - 1];
    }

    private static Instruction? MapInstruction(
        Instruction? source,
        IReadOnlyDictionary<Instruction, Instruction> instructions) =>
        source is null ? null : instructions[source];

    /// <summary>
    /// 把 graft 报错定位到补丁源码。实现程序集由 SourceCompiler 用 <c>-debug:portable</c> 编出，
    /// 每条 IL 都能回溯到 sequence point；取不到就退回原始消息，不让缺符号本身变成失败。
    ///
    /// 用「偏移不大于当前指令的最后一个 sequence point」而不是精确匹配：一条 C# 语句编成多条 IL，
    /// 只有首条挂点，精确匹配会让语句中段的报错丢掉行号。
    /// </summary>
    private sealed class SourceLocator
    {
        private MethodDefinition? _method;
        private Instruction? _instruction;

        public void Enter(MethodDefinition method)
        {
            _method = method;
            _instruction = null;
        }

        public void At(Instruction? instruction) => _instruction = instruction;

        public string Decorate(string message) =>
            Describe() is { } location ? location + ": " + message : message;

        private string? Describe()
        {
            var debug = _method?.DebugInformation;
            if (debug is null || !debug.HasSequencePoints)
                return null;
            var point = _instruction is null ? null : Nearest(debug, _instruction.Offset);
            point ??= debug.SequencePoints.FirstOrDefault(candidate => !candidate.IsHidden);
            return point is null ? null : $"{Path.GetFileName(point.Document.Url)}:{point.StartLine}";
        }

        private static SequencePoint? Nearest(MethodDebugInformation debug, int offset)
        {
            SequencePoint? best = null;
            foreach (var point in debug.SequencePoints)
            {
                if (point.IsHidden || point.Offset > offset)
                    continue;
                if (best is null || point.Offset > best.Offset)
                    best = point;
            }
            return best;
        }
    }

    private sealed class ReferenceMapper(
        ModuleDefinition targetModule,
        IReadOnlySet<string> ownedAssemblyNames,
        SourceLocator locator,
        IReadOnlyCollection<string>? baseProxyMethods = null)
    {
        private readonly string _targetAssemblyName = targetModule.Assembly.Name.Name;
        private readonly IReadOnlySet<string> _ownedAssemblyNames = ownedAssemblyNames;
        private readonly Dictionary<MethodDefinition, MethodDefinition> _helpers = new();
        private readonly HashSet<string> _baseProxies = baseProxyMethods is null
            ? new(StringComparer.Ordinal)
            : new(baseProxyMethods, StringComparer.Ordinal);
        private readonly Dictionary<string, MethodDefinition> _baseProxyStubs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenAmbiguities = new(StringComparer.Ordinal);
        public List<BuildDiagnostic> AmbiguityDiagnostics { get; } = [];
        public readonly Dictionary<TypeDefinition, TypeDefinition> OwnedTypes = new();
        public readonly Dictionary<FieldDefinition, FieldDefinition> OwnedFields = new();
        private readonly Dictionary<string, GenericInstanceType> _genericInstances = new(StringComparer.Ordinal);

        /// <summary>本次 graft 里出现过的闭合泛型实例（已映射到目标程序集），按全名去重。</summary>
        public IReadOnlyCollection<string> GenericInstances => _genericInstances.Keys;

        /// <summary>登记一个实现程序集 helper 到它在目标程序集里的 grafted 副本。</summary>
        public void RegisterHelper(MethodDefinition implementation, MethodDefinition grafted) =>
            _helpers.Add(implementation, grafted);

        /// <summary>目标程序集里按全名取类型；找不到时补上源码位置再抛。</summary>
        private TypeDefinition FindTargetType(TypeReference type)
        {
            try
            {
                return targetModule.FindType(type.FullName);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(locator.Decorate(exception.Message));
            }
        }

        public TypeReference MapType(TypeReference type)
        {
            if (type is ByReferenceType byReference)
                return new ByReferenceType(MapType(byReference.ElementType));
            if (type is PointerType pointer)
                return new PointerType(MapType(pointer.ElementType));
            if (type is ArrayType array)
                return new ArrayType(MapType(array.ElementType), array.Rank);
            if (type is OptionalModifierType optional)
                return new OptionalModifierType(MapType(optional.ModifierType), MapType(optional.ElementType));
            if (type is RequiredModifierType required)
                return new RequiredModifierType(MapType(required.ModifierType), MapType(required.ElementType));
            if (type is GenericInstanceType generic)
            {
                var mapped = new GenericInstanceType(MapType(generic.ElementType));
                foreach (var argument in generic.GenericArguments)
                    mapped.GenericArguments.Add(MapType(argument));
                // 闭合实例能否被调用，取决于 IL2CPP 有没有为它生成过代码；工具本身证明不了，
                // 只能登记下来交给 GenericInstanceProbe 去元数据里找证据。
                _genericInstances.TryAdd(mapped.FullName, mapped);
                return mapped;
            }
            if (type is GenericParameter)
                throw new NotSupportedException(locator.Decorate(
                    $"Open generic parameter is not supported: {type.FullName}. " +
                    "Only closed generic instances can be rebound."));

            var assemblyName = AssemblyName(type.Scope);
            if (assemblyName == _targetAssemblyName)
                return FindTargetType(type);
            if (assemblyName is not null && _ownedAssemblyNames.Contains(assemblyName))
                return type.Resolve() is { } owned && OwnedTypes.TryGetValue(owned, out var grafted) ? grafted
                    : throw new NotSupportedException(locator.Decorate($"Implementation-owned type was not discovered: {type.FullName}"));
            return targetModule.ImportReference(type);
        }

        public MethodReference MapMethod(MethodReference method)
        {
            // 泛型方法实例（Foo.Bar<Baz>(...)）：先映射元素方法，再逐个映射实参重建。
            // 上游 CodeTranslator.writeMethod 的 IsGenericInstance 分支保存方法泛型实参。
            if (method is GenericInstanceMethod genericInstanceMethod)
            {
                var mappedElement = MapMethod(genericInstanceMethod.ElementMethod);
                var mappedInstance = new GenericInstanceMethod(mappedElement);
                foreach (var argument in genericInstanceMethod.GenericArguments)
                    mappedInstance.GenericArguments.Add(MapType(argument));
                return mappedInstance;
            }

            if (method.DeclaringType is ArrayType arrayType)
            {
                var mappedArray = MapType(arrayType);
                var mappedArrayMethod = new MethodReference(method.Name, MapType(method.ReturnType), mappedArray)
                {
                    HasThis = method.HasThis,
                    ExplicitThis = method.ExplicitThis,
                    CallingConvention = method.CallingConvention,
                };
                foreach (var parameter in method.Parameters)
                    mappedArrayMethod.Parameters.Add(new ParameterDefinition(parameter.Name, parameter.Attributes, MapType(parameter.ParameterType)));
                return targetModule.ImportReference(mappedArrayMethod);
            }

            var assemblyName = AssemblyName(method.DeclaringType.Scope);
            if (assemblyName is not null && _ownedAssemblyNames.Contains(assemblyName))
            {
                // 实现程序集自有方法改绑到 grafted helper；它会经由 process_cfg 的
                // new methods 段被 InjectFix 翻译成补丁内部方法（CallType.Internal）。
                if (method.Resolve() is { } definition && _helpers.TryGetValue(definition, out var helper))
                    return helper;
                throw new InvalidDataException(locator.Decorate(
                    $"Implementation-owned call was not grafted as a helper: {method.FullName}"));
            }
            if (assemblyName != _targetAssemblyName)
            {
                TryCheckReturnTypeAmbiguity(method);
                return targetModule.ImportReference(method);
            }

            // 声明类型可以是闭合泛型实例（Container<Item>）。定义永远在元素类型
            // 上，所以先剥到元素类型再匹配；匹配用开放签名（定义里是 !0，不是实参）。
            var declaringType = method.DeclaringType;
            var definitionType = FindTargetType(declaringType.GetElementType());
            var match = TryResolveBaseProxy(definitionType, method) ?? FindTargetMethod(definitionType, method);
            CheckReturnTypeAmbiguity(definitionType, match);
            return declaringType is GenericInstanceType instance
                ? MakeGeneric(match, MapType(instance))
                : match;
        }

        private MethodDefinition? TryResolveBaseProxy(TypeDefinition definitionType, MethodReference method)
        {
            if (_baseProxies.Count == 0 || !method.HasThis) return null;
            if (!method.Name.StartsWith("__iFixBaseProxy_", StringComparison.Ordinal) &&
                !method.Name.StartsWith("<>iFixBaseProxy_", StringComparison.Ordinal))
                return null;

            var mappedReturn = MapType(method.ReturnType);
            var mappedParams = method.Parameters.Select(p => MapType(p.ParameterType)).ToArray();

            string? matchedName = null;
            var candidates = method.Name.StartsWith("__iFixBaseProxy_", StringComparison.Ordinal)
                ? new[] { method.Name, "<>iFixBaseProxy_" + method.Name[16..] }
                : new[] { method.Name };

            foreach (var candidateName in candidates)
            {
                var probe = new MethodReference(candidateName, mappedReturn, definitionType) { HasThis = true };
                foreach (var paramType in mappedParams)
                    probe.Parameters.Add(new ParameterDefinition(paramType));
                if (_baseProxies.Contains(probe.FullName))
                {
                    matchedName = candidateName;
                    break;
                }
            }
            if (matchedName is null) return null;

            var key = $"{definitionType.FullName}::{matchedName}({string.Join(",", mappedParams.Select(p => p.FullName))})";
            if (_baseProxyStubs.TryGetValue(key, out var existing))
                return existing;

            // Emit an extern-only stub on the target type (not registered in process_cfg)
            // so InjectFix emits CallExtern to the native base proxy already present in the binary.
            var stub = new MethodDefinition(matchedName, MethodAttributes.Public | MethodAttributes.HideBySig, mappedReturn)
            {
                HasThis = true,
            };
            for (var i = 0; i < method.Parameters.Count; i++)
                stub.Parameters.Add(new ParameterDefinition(method.Parameters[i].Name, method.Parameters[i].Attributes, mappedParams[i]));
            stub.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            stub.Body.Instructions.Add(Instruction.Create(OpCodes.Throw));
            definitionType.Methods.Add(stub);
            _baseProxyStubs.Add(key, stub);
            return stub;
        }

        private void TryCheckReturnTypeAmbiguity(MethodReference method)
        {
            try
            {
                var declaring = method.DeclaringType.GetElementType().Resolve();
                if (declaring is not null)
                    CheckReturnTypeAmbiguity(declaring, method);
            }
            catch
            {
                // Optional external metadata lookup must never block grafting.
            }
        }

        private void CheckReturnTypeAmbiguity(TypeDefinition declaringType, MethodReference method)
        {
            if (method.Name is ".ctor" or ".cctor") return;
            var sameParams = declaringType.Methods.Where(candidate =>
                candidate.Name == method.Name &&
                candidate.GenericParameters.Count == method.GenericParameters.Count &&
                candidate.Parameters.Count == method.Parameters.Count &&
                candidate.Parameters.Zip(method.Parameters).All(pair =>
                    SameSignatureType(pair.First.ParameterType, pair.Second.ParameterType))).ToList();
            if (sameParams.Count <= 1) return;
            var returnTypes = sameParams.Select(candidate => candidate.ReturnType.FullName).Distinct(StringComparer.Ordinal).ToArray();
            if (returnTypes.Length <= 1) return;

            var decorated = locator.Decorate(
                $"Method {method.FullName} has {returnTypes.Length} overloads on {declaringType.FullName} " +
                $"with identical parameter types and distinct return types ({string.Join(", ", returnTypes)}). " +
                "IFix method keys omit return types, so runtime reflection order determines binding.");
            if (_seenAmbiguities.Add(method.FullName + "|" + decorated))
            {
                AmbiguityDiagnostics.Add(new BuildDiagnostic
                {
                    Severity = "warn",
                    Rule = "return-type-ambiguity",
                    Method = method.FullName,
                    Message = decorated,
                });
            }
        }

        private MethodDefinition FindTargetMethod(TypeDefinition type, MethodReference method)
        {
            var matches = type.Methods.Where(candidate =>
                candidate.Name == method.Name &&
                candidate.HasThis == method.HasThis &&
                candidate.GenericParameters.Count == method.GenericParameters.Count &&
                candidate.Parameters.Count == method.Parameters.Count &&
                SameSignatureType(candidate.ReturnType, method.ReturnType) &&
                candidate.Parameters.Zip(method.Parameters).All(pair =>
                    SameSignatureType(pair.First.ParameterType, pair.Second.ParameterType))).ToList();
            return matches.Count switch
            {
                1 => matches[0],
                0 => throw new InvalidDataException(locator.Decorate(
                    $"Unable to rebind target method: {method.FullName}")),
                _ => throw new InvalidDataException(locator.Decorate(
                    $"Ambiguous target method rebind: {method.FullName}")),
            };
        }

        /// <summary>
        /// 在闭合泛型实例上重建成员引用。签名照抄**定义**的开放形态（!0 / !!0）——MemberRef
        /// 的签名本来就写在定义的泛型形参上，实参只出现在声明类型里。
        /// </summary>
        private static MethodReference MakeGeneric(MethodDefinition definition, TypeReference declaringType)
        {
            var reference = new MethodReference(definition.Name, definition.ReturnType, declaringType)
            {
                HasThis = definition.HasThis,
                ExplicitThis = definition.ExplicitThis,
                CallingConvention = definition.CallingConvention,
            };
            foreach (var parameter in definition.Parameters)
                reference.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
            foreach (var generic in definition.GenericParameters)
                reference.GenericParameters.Add(new GenericParameter(generic.Name, reference));
            return reference;
        }

        public FieldReference MapField(FieldReference field)
        {
            var assemblyName = AssemblyName(field.DeclaringType.Scope);
            if (assemblyName is not null && _ownedAssemblyNames.Contains(assemblyName))
                return field.Resolve() is { } owned && OwnedFields.TryGetValue(owned, out var grafted) ? grafted
                    : throw new NotSupportedException(locator.Decorate($"Implementation-owned field was not discovered: {field.FullName}"));
            if (assemblyName != _targetAssemblyName)
                return targetModule.ImportReference(field);

            var declaringType = field.DeclaringType;
            var definitionType = FindTargetType(declaringType.GetElementType());
            var matches = definitionType.Fields.Where(candidate =>
                candidate.Name == field.Name &&
                SameSignatureType(candidate.FieldType, field.FieldType)).ToList();
            var match = matches.Count switch
            {
                1 => matches[0],
                0 => throw new InvalidDataException(locator.Decorate(
                    $"Unable to rebind target field: {field.FullName}")),
                _ => throw new InvalidDataException(locator.Decorate(
                    $"Ambiguous target field rebind: {field.FullName}")),
            };
            if (declaringType is not GenericInstanceType instance)
                return match;

            // 上游不支持字段类型中的嵌套泛型形参：CodeTranslator.Serialize 的
            // "add field type" 循环调 addExternType(fieldType) 时**不传 contextType**，
            // 只对 fieldType.IsGenericParameter（裸 T）单独做一次 ResolveGenericArgument。
            // 字段类型里嵌着形参（T[]、List<T> …）时它既不会被解开、也没有上下文可解，
            // GetAssemblyQualifiedName 会在 ResolveGenericArgument(gp, null) 上抛 NRE。
            // 方法签名没有这个问题——writeMethod/addExternMethod 那边是传了 DeclaringType 的。
            // 在 build 阶段带源码位置报错，避免上游在 generate 阶段抛出 NRE。
            if (match.FieldType.ContainsGenericParameter && match.FieldType is not GenericParameter)
                throw new NotSupportedException(locator.Decorate(
                    $"Field {field.FullName} has type {match.FieldType.FullName}, which nests a type " +
                    "parameter of its declaring generic type. InjectFix only resolves a bare type parameter " +
                    "in field types, so this would crash CodeTranslator.Serialize. Reach the value through " +
                    "a property or a non-generic accessor instead."));
            return new FieldReference(match.Name, match.FieldType, MapType(instance));
        }

        /// <summary>
        /// 比较签名位置上的两个类型。泛型形参按「归属种类 + 序号」比而不是按名字：MemberRef 的
        /// 签名里写的是 !0 / !!0，Cecil 给它们的 Name 未必等于定义里的 T，按 FullName 比会全不匹配。
        /// </summary>
        public static bool SameSignatureType(TypeReference left, TypeReference right)
        {
            if (left is GenericParameter leftParameter)
                return right is GenericParameter rightParameter
                    && leftParameter.Type == rightParameter.Type
                    && leftParameter.Position == rightParameter.Position;
            if (right is GenericParameter)
                return false;

            if (left is GenericInstanceType leftInstance)
                return right is GenericInstanceType rightInstance
                    && SameSignatureType(leftInstance.ElementType, rightInstance.ElementType)
                    && leftInstance.GenericArguments.Count == rightInstance.GenericArguments.Count
                    && leftInstance.GenericArguments.Zip(rightInstance.GenericArguments)
                        .All(pair => SameSignatureType(pair.First, pair.Second));
            if (right is GenericInstanceType)
                return false;

            if (left is ArrayType leftArray)
                return right is ArrayType rightArray
                    && leftArray.Rank == rightArray.Rank
                    && SameSignatureType(leftArray.ElementType, rightArray.ElementType);
            if (left is ByReferenceType leftByReference)
                return right is ByReferenceType rightByReference
                    && SameSignatureType(leftByReference.ElementType, rightByReference.ElementType);
            if (left is PointerType leftPointer)
                return right is PointerType rightPointer
                    && SameSignatureType(leftPointer.ElementType, rightPointer.ElementType);

            // Equal namespace/name pairs in different dependencies denote different CLR types.
            return left.FullName == right.FullName && TypeAssemblyIdentity(left) == TypeAssemblyIdentity(right);
        }

        private static string TypeAssemblyIdentity(TypeReference type) => type.Scope switch
        {
            // net471 compilation retargets the signed .NET 2 core contract to
            // .NET 4. Unity metadata can retain both references in one module.
            // Keep strict identity for all other assemblies and signing keys.
            AssemblyNameReference assembly when assembly.Name == "mscorlib"
                && (assembly.Version == new Version(2, 0, 0, 0) || assembly.Version == new Version(4, 0, 0, 0))
                && string.IsNullOrEmpty(assembly.Culture)
                && Convert.ToHexStringLower(assembly.PublicKeyToken ?? []) == "b77a5c561934e089"
                => "mscorlib, Culture=neutral, PublicKeyToken=b77a5c561934e089",
            // Unity's .NET 4 System.Core facade uses the platform key while
            // the net471 compiler reference uses the desktop framework key.
            AssemblyNameReference assembly when assembly.Name == "System.Core"
                && assembly.Version == new Version(4, 0, 0, 0)
                && string.IsNullOrEmpty(assembly.Culture)
                && Convert.ToHexStringLower(assembly.PublicKeyToken ?? []) is "b77a5c561934e089" or "7cec85d7bea7798e"
                => "System.Core, Version=4.0.0.0, Culture=neutral, FrameworkContract",
            AssemblyNameReference assembly => assembly.FullName,
            ModuleDefinition module => module.Assembly.Name.FullName,
            ModuleReference module => type.Module.Assembly.Name.FullName + "/" + module.Name,
            _ => throw new NotSupportedException("Unsupported signature type scope: " + type.FullName),
        };

        private static string? AssemblyName(IMetadataScope scope) => scope switch
        {
            AssemblyNameReference assembly => assembly.Name,
            ModuleDefinition module => module.Assembly.Name.Name,
            ModuleReference module => Path.GetFileNameWithoutExtension(module.Name),
            _ => null,
        };
    }
}
