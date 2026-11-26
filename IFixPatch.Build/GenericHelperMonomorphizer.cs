using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build;

/// <summary>
/// Monomorphizes closed calls to implementation-owned generic static helper methods
/// (e.g. <c>Helpers.Sum&lt;int&gt;(list)</c>) into ordinary non-generic helper methods
/// on their declaring type before grafting and InjectFix translation.
/// </summary>
internal static class GenericHelperMonomorphizer
{
    private const int MaxMonomorphizations = 256;
    private const int MaxGenericDepth = 16;

    public static void Monomorphize(
        ModuleDefinition implementationModule,
        IEnumerable<MethodDefinition> roots,
        IReadOnlyDictionary<string, string>? typeBindings = null) =>
        Monomorphize([implementationModule], roots, typeBindings);

    public static void Monomorphize(
        IReadOnlyList<ModuleDefinition> implementationModules,
        IEnumerable<MethodDefinition> roots,
        IReadOnlyDictionary<string, string>? typeBindings = null)
    {
        var ownedAssemblies = implementationModules
            .Select(m => m.Assembly.Name.Name)
            .ToHashSet(StringComparer.Ordinal);
        bool IsOwned(TypeReference type)
        {
            var elem = type.GetElementType();
            var scope = elem.Scope switch
            {
                AssemblyNameReference a => a.Name,
                ModuleDefinition m => m.Assembly.Name.Name,
                _ => null,
            };
            return scope is not null && ownedAssemblies.Contains(scope);
        }

        var worklist = new Queue<MethodDefinition>();
        var scannedMethods = new HashSet<MethodDefinition>();
        var scannedTypes = new HashSet<TypeDefinition>();
        var specializations = new Dictionary<string, MethodDefinition>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(
            implementationModules.SelectMany(mod => mod.AllTypes()).SelectMany(t => t.Methods).Select(m => $"{m.DeclaringType.FullName}::{m.Name}"),
            StringComparer.Ordinal);

        void EnqueueMethod(MethodDefinition? method)
        {
            if (method is null || method.HasGenericParameters || method.DeclaringType.HasGenericParameters)
                return;
            if (scannedMethods.Add(method))
                worklist.Enqueue(method);
        }

        void EnqueueOwnedType(TypeReference? reference)
        {
            if (reference is null) return;
            if (reference is GenericInstanceType git)
            {
                foreach (var arg in git.GenericArguments) EnqueueOwnedType(arg);
                EnqueueOwnedType(git.ElementType);
                return;
            }
            if (reference is TypeSpecification spec)
            {
                EnqueueOwnedType(spec.ElementType);
                return;
            }
            if (!IsOwned(reference) || reference.Resolve() is not { } td || td.HasGenericParameters)
                return;
            if (!scannedTypes.Add(td)) return;
            EnqueueOwnedType(td.BaseType);
            foreach (var itf in td.Interfaces) EnqueueOwnedType(itf.InterfaceType);
            foreach (var f in td.Fields) EnqueueOwnedType(f.FieldType);
            foreach (var m in td.Methods.Where(m => !m.IsStatic || m.IsConstructor || m.IsSpecialName))
                EnqueueMethod(m);
        }

        foreach (var root in roots)
            EnqueueMethod(root);

        if (typeBindings is not null)
        {
            foreach (var key in typeBindings.Keys)
            {
                var td = implementationModules.Select(mod => mod.GetType(key)).FirstOrDefault(t => t is not null);
                if (td is not null)
                {
                    EnqueueOwnedType(td);
                    foreach (var m in td.Methods) EnqueueMethod(m);
                }
            }
        }

        while (worklist.TryDequeue(out var method))
        {
            EnqueueOwnedType(method.DeclaringType);
            EnqueueOwnedType(method.ReturnType);
            foreach (var p in method.Parameters) EnqueueOwnedType(p.ParameterType);
            if (!method.HasBody) continue;
            foreach (var v in method.Body.Variables) EnqueueOwnedType(v.VariableType);
            foreach (var eh in method.Body.ExceptionHandlers) EnqueueOwnedType(eh.CatchType);

            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.Operand is TypeReference typeOp)
                {
                    EnqueueOwnedType(typeOp);
                    continue;
                }
                if (instruction.Operand is FieldReference fieldOp)
                {
                    EnqueueOwnedType(fieldOp.DeclaringType);
                    EnqueueOwnedType(fieldOp.FieldType);
                    continue;
                }
                if (instruction.Operand is not MethodReference call)
                    continue;

                EnqueueOwnedType(call.DeclaringType);
                EnqueueOwnedType(call.ReturnType);
                foreach (var p in call.Parameters) EnqueueOwnedType(p.ParameterType);

                if (call is GenericInstanceMethod gim)
                {
                    foreach (var arg in gim.GenericArguments) EnqueueOwnedType(arg);
                    if (IsOwned(gim.DeclaringType) && gim.ElementMethod.Resolve() is { } def &&
                        def.IsStatic && def.HasGenericParameters && !def.DeclaringType.HasGenericParameters && def.HasBody)
                    {
                        var specialized = GetOrCreateSpecialization(def, gim.GenericArguments.ToArray(), specializations, usedNames, def.Module);
                        instruction.Operand = specialized;
                        EnqueueMethod(specialized);
                        continue;
                    }
                }

                if (IsOwned(call.DeclaringType) && call.Resolve() is { } callee)
                    EnqueueMethod(callee);
            }
        }
    }

    private static MethodDefinition GetOrCreateSpecialization(
        MethodDefinition template,
        IReadOnlyList<TypeReference> methodArgs,
        Dictionary<string, MethodDefinition> specializations,
        HashSet<string> usedNames,
        ModuleDefinition module)
    {
        foreach (var arg in methodArgs)
        {
            if (ContainsOpenGenericParameter(arg))
                throw new NotSupportedException($"Generic helper '{template.FullName}' called with open generic type argument '{arg.FullName}'.");
            if (GenericNestingDepth(arg) > MaxGenericDepth)
                throw new NotSupportedException($"Unbounded recursive generic helper instantiation detected for '{template.FullName}' with argument '{arg.FullName}'.");
        }

        var key = template.FullName + "<" + string.Join(",", methodArgs.Select(a => a.FullName)) + ">";
        if (specializations.TryGetValue(key, out var existing))
            return existing;

        if (specializations.Count >= MaxMonomorphizations)
            throw new NotSupportedException(
                $"Generic helper monomorphization exceeded limit ({MaxMonomorphizations}) at '{key}'. " +
                "Check for unbounded recursive generic instantiations.");

        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
        var baseName = $"{template.Name}__mono_{suffix}";
        var name = baseName;
        var counter = 1;
        while (!usedNames.Add($"{template.DeclaringType.FullName}::{name}"))
            name = $"{baseName}_{counter++}";

        var attributes = (template.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public;
        var spec = new MethodDefinition(name, attributes, SubstituteType(template.ReturnType, methodArgs, module))
        {
            HasThis = template.HasThis,
            ExplicitThis = template.ExplicitThis,
            CallingConvention = template.CallingConvention,
        };
        foreach (var param in template.Parameters)
        {
            var clonedParam = new ParameterDefinition(param.Name, param.Attributes, SubstituteType(param.ParameterType, methodArgs, module));
            if (param.HasConstant) clonedParam.Constant = param.Constant;
            spec.Parameters.Add(clonedParam);
        }

        template.DeclaringType.Methods.Add(spec);
        specializations[key] = spec;

        CloneAndSubstituteBody(template, spec, methodArgs, module);
        return spec;
    }

    private static void CloneAndSubstituteBody(
        MethodDefinition template,
        MethodDefinition spec,
        IReadOnlyList<TypeReference> methodArgs,
        ModuleDefinition module)
    {
        var sourceBody = template.Body;
        var targetBody = spec.Body;
        targetBody.InitLocals = sourceBody.InitLocals;
        targetBody.MaxStackSize = sourceBody.MaxStackSize;

        var varMap = new Dictionary<VariableDefinition, VariableDefinition>(sourceBody.Variables.Count);
        foreach (var variable in sourceBody.Variables)
        {
            var cloned = new VariableDefinition(SubstituteType(variable.VariableType, methodArgs, module));
            targetBody.Variables.Add(cloned);
            varMap[variable] = cloned;
        }

        var paramMap = new Dictionary<ParameterDefinition, ParameterDefinition>(template.Parameters.Count);
        for (var i = 0; i < template.Parameters.Count; i++)
            paramMap[template.Parameters[i]] = spec.Parameters[i];

        var instrMap = new Dictionary<Instruction, Instruction>(sourceBody.Instructions.Count);
        foreach (var src in sourceBody.Instructions)
        {
            var dst = CloneInstructionShell(src, varMap, paramMap, methodArgs, module);
            instrMap[src] = dst;
            targetBody.Instructions.Add(dst);
        }

        // Fix branch / switch targets
        foreach (var src in sourceBody.Instructions)
        {
            var dst = instrMap[src];
            if (src.Operand is Instruction branchTarget)
                dst.Operand = instrMap[branchTarget];
            else if (src.Operand is Instruction[] switchTargets)
                dst.Operand = switchTargets.Select(t => instrMap[t]).ToArray();
        }

        foreach (var eh in sourceBody.ExceptionHandlers)
        {
            targetBody.ExceptionHandlers.Add(new ExceptionHandler(eh.HandlerType)
            {
                CatchType = eh.CatchType is null ? null : SubstituteType(eh.CatchType, methodArgs, module),
                TryStart = eh.TryStart is null ? null : instrMap[eh.TryStart],
                TryEnd = eh.TryEnd is null ? null : instrMap[eh.TryEnd],
                FilterStart = eh.FilterStart is null ? null : instrMap[eh.FilterStart],
                HandlerStart = eh.HandlerStart is null ? null : instrMap[eh.HandlerStart],
                HandlerEnd = eh.HandlerEnd is null ? null : instrMap[eh.HandlerEnd],
            });
        }

        // Preserve debug sequence points for source-location diagnostics
        if (template.DebugInformation.HasSequencePoints)
        {
            foreach (var sp in template.DebugInformation.SequencePoints)
            {
                var srcInstr = sourceBody.Instructions.FirstOrDefault(i => i.Offset == sp.Offset);
                if (srcInstr is not null && instrMap.TryGetValue(srcInstr, out var dstInstr))
                {
                    spec.DebugInformation.SequencePoints.Add(new SequencePoint(dstInstr, sp.Document)
                    {
                        StartLine = sp.StartLine,
                        StartColumn = sp.StartColumn,
                        EndLine = sp.EndLine,
                        EndColumn = sp.EndColumn,
                    });
                }
            }
        }
    }

    private static Instruction CloneInstructionShell(
        Instruction src,
        Dictionary<VariableDefinition, VariableDefinition> varMap,
        Dictionary<ParameterDefinition, ParameterDefinition> paramMap,
        IReadOnlyList<TypeReference> methodArgs,
        ModuleDefinition module)
    {
        var opCode = ExpandShortBranch(src.OpCode);
        return src.Operand switch
        {
            null => Instruction.Create(opCode),
            sbyte v => Instruction.Create(opCode, v),
            byte v => Instruction.Create(opCode, v),
            int v => Instruction.Create(opCode, v),
            long v => Instruction.Create(opCode, v),
            float v => Instruction.Create(opCode, v),
            double v => Instruction.Create(opCode, v),
            string v => Instruction.Create(opCode, v),
            Instruction => Instruction.Create(opCode, src), // patched in second pass
            Instruction[] => Instruction.Create(opCode, Array.Empty<Instruction>()), // patched in second pass
            VariableDefinition v => Instruction.Create(opCode, varMap[v]),
            ParameterDefinition p => Instruction.Create(opCode, paramMap[p]),
            TypeReference t => Instruction.Create(opCode, SubstituteType(t, methodArgs, module)),
            FieldReference f => Instruction.Create(opCode, SubstituteField(f, methodArgs, module)),
            MethodReference m => Instruction.Create(opCode, SubstituteMethod(m, methodArgs, module)),
            _ => throw new NotSupportedException($"Unsupported operand kind '{src.Operand.GetType().Name}' in generic helper."),
        };
    }

    private static TypeReference SubstituteType(TypeReference type, IReadOnlyList<TypeReference> methodArgs, ModuleDefinition module)
    {
        switch (type)
        {
            case GenericParameter gp:
                return gp.Type == GenericParameterType.Method ? methodArgs[gp.Position] : gp;
            case ArrayType arr:
                var elemArr = SubstituteType(arr.ElementType, methodArgs, module);
                if (arr.IsVector) return new ArrayType(elemArr);
                var multi = new ArrayType(elemArr, arr.Rank);
                for (var i = 0; i < arr.Dimensions.Count; i++) multi.Dimensions[i] = arr.Dimensions[i];
                return multi;
            case ByReferenceType byRef:
                return new ByReferenceType(SubstituteType(byRef.ElementType, methodArgs, module));
            case PointerType ptr:
                return new PointerType(SubstituteType(ptr.ElementType, methodArgs, module));
            case PinnedType pinned:
                return new PinnedType(SubstituteType(pinned.ElementType, methodArgs, module));
            case OptionalModifierType optMod:
                return new OptionalModifierType(
                    SubstituteType(optMod.ModifierType, methodArgs, module),
                    SubstituteType(optMod.ElementType, methodArgs, module));
            case RequiredModifierType reqMod:
                return new RequiredModifierType(
                    SubstituteType(reqMod.ModifierType, methodArgs, module),
                    SubstituteType(reqMod.ElementType, methodArgs, module));
            case GenericInstanceType git:
                var cloned = new GenericInstanceType(SubstituteType(git.ElementType, methodArgs, module));
                foreach (var arg in git.GenericArguments)
                    cloned.GenericArguments.Add(SubstituteType(arg, methodArgs, module));
                return cloned;
            default:
                return type;
        }
    }

    private static FieldReference SubstituteField(FieldReference field, IReadOnlyList<TypeReference> methodArgs, ModuleDefinition module)
    {
        if (!ContainsMethodGenericParameter(field.DeclaringType) && !ContainsMethodGenericParameter(field.FieldType))
            return field;
        return new FieldReference(
            field.Name,
            SubstituteType(field.FieldType, methodArgs, module),
            SubstituteType(field.DeclaringType, methodArgs, module));
    }

    private static MethodReference SubstituteMethod(MethodReference method, IReadOnlyList<TypeReference> methodArgs, ModuleDefinition module)
    {
        if (method is GenericInstanceMethod gim)
        {
            // For a GenericInstanceMethod (e.g. CountOf<T>(List<T>)), method-level generic parameters (!!N)
            // inside gim.ElementMethod's own signature belong to gim.ElementMethod, NOT the enclosing template.
            // Only substitute DeclaringType (if generic) and gim.GenericArguments using the enclosing methodArgs.
            var elem = gim.ElementMethod;
            if (ContainsMethodGenericParameter(elem.DeclaringType))
            {
                var rewrittenElem = new MethodReference(elem.Name, elem.ReturnType, SubstituteType(elem.DeclaringType, methodArgs, module))
                {
                    HasThis = elem.HasThis,
                    ExplicitThis = elem.ExplicitThis,
                    CallingConvention = elem.CallingConvention,
                };
                foreach (var gp in elem.GenericParameters)
                    rewrittenElem.GenericParameters.Add(new GenericParameter(gp.Name, rewrittenElem));
                foreach (var p in elem.Parameters)
                    rewrittenElem.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
                elem = rewrittenElem;
            }
            var cloned = new GenericInstanceMethod(elem);
            foreach (var arg in gim.GenericArguments)
                cloned.GenericArguments.Add(SubstituteType(arg, methodArgs, module));
            return cloned;
        }

        // Only rewrite DeclaringType and method-level generic parameters (!!N).
        // Type-level generic parameters (!N) on methods of GenericInstanceType (e.g. List<T>.Add(!0))
        // must remain !N bound to the declaring type definition.
        var needsDeclRewrite = ContainsMethodGenericParameter(method.DeclaringType);
        var needsSigRewrite = ContainsMethodGenericParameter(method.ReturnType) ||
                              method.Parameters.Any(p => ContainsMethodGenericParameter(p.ParameterType));
        if (!needsDeclRewrite && !needsSigRewrite)
            return method;

        var newDecl = SubstituteType(method.DeclaringType, methodArgs, module);
        var newRet = SubstituteType(method.ReturnType, methodArgs, module);
        var rewritten = new MethodReference(method.Name, newRet, newDecl)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };
        foreach (var gp in method.GenericParameters)
            rewritten.GenericParameters.Add(new GenericParameter(gp.Name, rewritten));
        foreach (var p in method.Parameters)
            rewritten.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, SubstituteType(p.ParameterType, methodArgs, module)));
        return rewritten;
    }

    private static bool ContainsMethodGenericParameter(TypeReference type) => type switch
    {
        GenericParameter gp => gp.Type == GenericParameterType.Method,
        GenericInstanceType git => ContainsMethodGenericParameter(git.ElementType) || git.GenericArguments.Any(ContainsMethodGenericParameter),
        TypeSpecification spec => ContainsMethodGenericParameter(spec.ElementType),
        _ => false,
    };

    private static bool ContainsOpenGenericParameter(TypeReference type) => type switch
    {
        GenericParameter => true,
        GenericInstanceType git => ContainsOpenGenericParameter(git.ElementType) || git.GenericArguments.Any(ContainsOpenGenericParameter),
        TypeSpecification spec => ContainsOpenGenericParameter(spec.ElementType),
        _ => false,
    };

    private static int GenericNestingDepth(TypeReference type) => type switch
    {
        GenericInstanceType git => 1 + (git.GenericArguments.Count == 0 ? 0 : git.GenericArguments.Max(GenericNestingDepth)),
        TypeSpecification spec => GenericNestingDepth(spec.ElementType),
        _ => 0,
    };

    private static OpCode ExpandShortBranch(OpCode op) => op.Code switch
    {
        Code.Br_S => OpCodes.Br,
        Code.Brfalse_S => OpCodes.Brfalse,
        Code.Brtrue_S => OpCodes.Brtrue,
        Code.Beq_S => OpCodes.Beq,
        Code.Bge_S => OpCodes.Bge,
        Code.Bgt_S => OpCodes.Bgt,
        Code.Ble_S => OpCodes.Ble,
        Code.Blt_S => OpCodes.Blt,
        Code.Bne_Un_S => OpCodes.Bne_Un,
        Code.Bge_Un_S => OpCodes.Bge_Un,
        Code.Bgt_Un_S => OpCodes.Bgt_Un,
        Code.Ble_Un_S => OpCodes.Ble_Un,
        Code.Blt_Un_S => OpCodes.Blt_Un,
        Code.Leave_S => OpCodes.Leave,
        _ => op,
    };
}
