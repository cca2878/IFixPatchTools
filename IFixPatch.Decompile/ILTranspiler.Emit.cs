using IFixPatch.Core;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace IFixPatch.Decompile;

public sealed partial class ILTranspiler
{
    /// <summary>当前方法内，实例形式负数字段操作数的接收者闭包（EmitBody 每次重置）。</summary>
    private Dictionary<int, int> _siteStorey = [];
    private Dictionary<int, int> _virtualSiteStorey = [];

    /// <summary>当前方法内，应改写成 Ldftn 的 Ldc_I4 站点：指令下标 → 委托目标方法。</summary>
    private Dictionary<int, MethodDefinition> _ldftnRewrite = [];

    // ---------- 主转译 ----------

    /// <summary>
    /// 只声明修复列表方法的签名并登记到桩表，不填方法体。
    /// 必须与填体分成两遍：修复列表方法可能调用稍后声明的方法，
    /// 若边声明边填体，先处理的那个引用后面还没声明的方法就会失败。
    /// </summary>
    public MethodDefinition? DeclareFix(FixEntry fx, TypeDefinition container, List<string> problems)
    {
        var res = new TranspileResult();
        var sig = fx.Method;

        var declAqn = sig.DeclaringTypeId >= 0 && sig.DeclaringTypeId < _p.ExternTypes.Count
            ? _p.ExternTypes[sig.DeclaringTypeId] : null;
        if (declAqn == null) { problems.Add("声明类型无效"); return null; }

        var declType = Import(declAqn);
        var realMethod = ResolveMethod(sig);
        TypeReference Close(TypeReference type)
        {
            var closed = Concretize(type, realMethod);
            if (closed == null || closed.ContainsGenericParameter)
            {
                problems.Add("修复方法签名缺少泛型实参: " + sig.Name);
                return _object;
            }
            return _module.ImportReference(closed);
        }
        var returnType = realMethod != null ? Close(realMethod.ReturnType) : _object;
        if (realMethod == null) res.Problems.Add("目标程序集里找不到原方法，返回类型退化为 object");

        // 统一发射为静态方法；实例方法把 this 显式化为首参，保证类型正确
        bool hasThis = realMethod?.HasThis ?? true;
        var name = $"{SanitizeName(sig.Name)}__m{fx.MethodId}";
        var method = new MethodDefinition(name,
            MethodAttributes.Public | MethodAttributes.Static, returnType);

        if (hasThis && declType != null)
            method.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, declType));
        for (int i = 0; i < sig.Params.Count; i++)
        {
            var pt = sig.Params[i].IsGeneric && realMethod != null
                ? Close(realMethod.Parameters[i].ParameterType)
                : TypeOf(sig.Params[i].TypeId, problems);
            var pn = realMethod != null && i < realMethod.Parameters.Count
                ? realMethod.Parameters[i].Name : $"arg{i}";
            method.Parameters.Add(new ParameterDefinition(pn, ParameterAttributes.None, pt));
        }

        container.Methods.Add(method);
        InternalStubs[fx.MethodId] = method;
        problems.AddRange(res.Problems);
        return method;
    }

    /// <summary>原始签名闭合后的参数（含实例接收者），供内部类型分析使用同一重载解析结果。</summary>
    internal TypeReference?[]? KnownFixParameters(ExternMethodSig signature)
    {
        var method = ResolveMethod(signature);
        if (method == null) return null;
        var parameters = new List<TypeReference?>();
        if (method.HasThis) parameters.Add(method.DeclaringType);
        foreach (var parameter in method.Parameters)
            parameters.Add(ImportOrNull(Concretize(parameter.ParameterType, method)) ?? _object);
        return [.. parameters];
    }

    /// <summary>为已声明的内部方法桩填充方法体（签名由 InternalSignatures 推出）。</summary>
    public TranspileResult TranspileInternal(IFixMethod m, MethodDefinition stub)
    {
        var res = new TranspileResult();
        EmitBody(m, stub, res.Problems);
        res.Problems.AddRange(TakeAnalysisProblems());
        res.Method = stub;
        res.Ok = true;
        return res;
    }

    /// <summary>解码 → 推断局部类型 → 发射指令 → 回填分支 → 建异常块。</summary>
    private void EmitBody(IFixMethod m, MethodDefinition method, List<string> problems)
    {
        var body = method.Body;
        body.Instructions.Clear();
        body.Variables.Clear();
        body.ExceptionHandlers.Clear();
        var il = body.GetILProcessor();

        var decoded = Decode(m, problems);
        if (decoded.Count == 0) { problems.Add("解码失败"); il.Append(Instruction.Create(OpCodes.Ret)); return; }
        int localCount = 0;
        if (decoded[0].Mnemonic == "StackSpace") localCount = decoded[0].Operand >> 16;
        var localTypes = new TypeReference?[localCount];

        var simObs = new SimObservations();
        SimulateForLocals(decoded, method, localTypes, simObs);
        problems.AddRange(simObs.Problems);
        _siteStorey = simObs.FieldSiteStorey;
        _virtualSiteStorey = simObs.VirtualSiteStorey;
        _ldftnRewrite = PlanDelegateTargets(decoded);
        for (int i = 0; i < localCount; i++)
            body.Variables.Add(new VariableDefinition(localTypes[i] ?? _object));

        var byIndex = new Dictionary<int, Instruction>();
        var pending = new List<(Instruction Ins, int TargetIfix)>();
        var pendingSwitch = new List<(Instruction Ins, List<int> Targets)>();

        foreach (var d in decoded)
        {
            if (d.Mnemonic == "StackSpace") continue;
            var first = body.Instructions.Count;
            Emit(il, d, method, body, problems, pending, pendingSwitch);
            if (body.Instructions.Count > first) byIndex[d.Index] = body.Instructions[first];
        }

        foreach (var (ins, target) in pending)
            ins.Operand = byIndex.TryGetValue(target, out var t) ? t : body.Instructions.Last();
        foreach (var (ins, targets) in pendingSwitch)
            ins.Operand = targets.Select(t => byIndex.TryGetValue(t, out var x) ? x : body.Instructions.Last()).ToArray();

        foreach (var eh in m.Handlers)
        {
            Instruction? At(int idx) => byIndex.TryGetValue(idx, out var x) ? x : null;
            var tryStart = At(eh.TryStart); var tryEnd = At(eh.TryEnd);
            var hStart = At(eh.HandlerStart); var hEnd = At(eh.HandlerEnd);
            if (tryStart == null || tryEnd == null && eh.TryEnd != m.Code.Count || hStart == null)
            {
                problems.Add($"异常块边界越界 try[{eh.TryStart}..{eh.TryEnd}) handler[{eh.HandlerStart}..{eh.HandlerEnd})");
                continue;
            }
            if (eh.HandlerType is 1 or 4)
            {
                problems.Add($"不支持的 VM 异常处理类型: {eh.HandlerType}");
                continue;
            }
            var h = new ExceptionHandler(eh.HandlerType == 0 ? ExceptionHandlerType.Catch : ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = tryEnd,
                HandlerStart = hStart,
                HandlerEnd = hEnd,
            };
            if (h.HandlerType == ExceptionHandlerType.Catch)
                h.CatchType = eh.CatchTypeId < 0 ? _object : TypeOf(eh.CatchTypeId);
            body.ExceptionHandlers.Add(h);
        }

        body.InitLocals = localCount > 0;
        if (body.Instructions.Count == 0 || body.Instructions[^1].OpCode.FlowControl is not
                (FlowControl.Return or FlowControl.Throw or FlowControl.Branch))
        {
            problems.Add("方法体缺少终止指令，已添加分析用 ret");
            il.Append(Instruction.Create(OpCodes.Ret));
        }
    }

    private Dictionary<int, MethodDefinition> PlanDelegateTargets(List<Decoded> decoded)
    {
        var plan = new Dictionary<int, MethodDefinition>();
        for (int k = 1; k < decoded.Count; k++)
        {
            if (decoded[k].Mnemonic != "Newobj" || decoded[k - 1].Mnemonic != "Ldc_I4") continue;
            if (!IsDelegateCtor(decoded[k].Operand & 0xFFFF)) continue;
            if (InternalStubs.TryGetValue(decoded[k - 1].Operand, out var target))
                plan[decoded[k - 1].Index] = target;
        }
        return plan;
    }

    private Instruction? Emit(ILProcessor il, Decoded d, MethodDefinition method, MethodBody body,
        List<string> problems, List<(Instruction, int)> pending, List<(Instruction, List<int>)> pendingSwitch)
    {
        var mn = d.Mnemonic;
        Instruction ins;

        switch (mn)
        {
            case "Ldarg":
                ins = ArgAccess(OpCodes.Ldarg, d.Operand, method, problems); break;
            case "Ldarga":
                ins = ArgAccess(OpCodes.Ldarga, d.Operand, method, problems); break;
            case "Starg":
                ins = ArgAccess(OpCodes.Starg, d.Operand, method, problems); break;
            case "Ldloc":
                ins = LocalAccess(OpCodes.Ldloc, d.Operand, body); break;
            case "Ldloca":
                ins = LocalAccess(OpCodes.Ldloca, d.Operand, body); break;
            case "Stloc":
                ins = LocalAccess(OpCodes.Stloc, d.Operand, body); break;

            case "Ldc_I4":
                ins = _ldftnRewrite.TryGetValue(d.Index, out var dlgTarget)
                    ? Instruction.Create(OpCodes.Ldftn, dlgTarget)
                    : Instruction.Create(OpCodes.Ldc_I4, d.Operand);
                break;
            case "Ldc_I8": ins = Instruction.Create(OpCodes.Ldc_I8, d.InlineI8); break;
            case "Ldc_R4": ins = Instruction.Create(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle(d.Operand)); break;
            case "Ldc_R8": ins = Instruction.Create(OpCodes.Ldc_R8, d.InlineR8); break;
            case "Ldstr":
                ins = Instruction.Create(OpCodes.Ldstr,
                    d.Operand >= 0 && d.Operand < _p.InternStrings.Count ? _p.InternStrings[d.Operand] : "");
                break;

            case "CallExtern":
            case "Newobj":
                {
                    var mr = MethodOf(d.Operand & 0xFFFF);
                    if (mr == null)
                    {
                        problems.Add($"[{d.Index}] {mn} 解析不到 extern#{d.Operand & 0xFFFF}");
                        return EmitPlaceholder(il);
                    }
                    var op = mn == "Newobj" ? OpCodes.Newobj : OpCodes.Call;
                    ins = Instruction.Create(op, mr);
                    break;
                }
            case "Call":
            case "Callvirt":
                {
                    int targetId = d.Operand & 0xFFFF;
                    if (!InternalStubs.TryGetValue(targetId, out var stub))
                    {
                        problems.Add($"[{d.Index}] {mn} 找不到内部方法 method#{targetId} 的桩");
                        return EmitPlaceholder(il);
                    }
                    ins = Instruction.Create(OpCodes.Call, stub);
                    break;
                }
            case "Callvirtvirt":
                ins = Instruction.Create(OpCodes.Call, VirtualDispatcher(d.Operand & 0xffff, (int)((uint)d.Operand >> 16), false, _virtualSiteStorey.GetValueOrDefault(d.Index, -1)));
                break;
            case "Newanon":
                {
                    if (!Storeys.TryGetValue(d.Operand, out var sd))
                    {
                        problems.Add($"[{d.Index}] Newanon 找不到 anonStorey#{d.Operand} 的合成类型");
                        return EmitPlaceholder(il);
                    }
                    ins = Instruction.Create(OpCodes.Newobj, sd.Ctor);
                    break;
                }
            case "Ldvirtftn2":
                il.Append(Instruction.Create(OpCodes.Pop));
                il.Append(Instruction.Create(OpCodes.Dup));
                ins = Instruction.Create(OpCodes.Call, VirtualDispatcher(d.Operand & 0xffff, 1, true, _virtualSiteStorey.GetValueOrDefault(d.Index, -1)));
                break;

            case "Ldftn":
            case "Ldvirtftn":
                {
                    var mr = MethodOf(d.Operand);
                    if (mr == null)
                    {
                        problems.Add($"[{d.Index}] {mn} 解析不到 extern#{d.Operand}");
                        return EmitPlaceholder(il);
                    }
                    OpCodeTable.TryGet(mn, out var lop);
                    ins = Instruction.Create(lop, mr);
                    break;
                }

            case "Ldfld":
            case "Ldflda":
            case "Stfld":
            case "Ldsfld":
            case "Ldsflda":
            case "Stsfld":
                {
                    if (d.Operand < 0)
                    {
                        int negIdx = -(d.Operand + 1);
                        bool instanceForm = mn is "Ldfld" or "Stfld" or "Ldflda";

                        if (instanceForm)
                        {
                            if (_siteStorey.TryGetValue(d.Index, out int si) &&
                                Storeys.TryGetValue(si, out var sd) &&
                                negIdx < sd.Fields.Count)
                            {
                                OpCodeTable.TryGet(mn, out var sop);
                                ins = Instruction.Create(sop, sd.Fields[negIdx]);
                                break;
                            }

                            problems.Add($"[{d.Index}] {mn} 的接收者推不出所属闭包，闭包字段 [{negIdx}] 退化为未定位 holder");
                            var uf = UnresolvedField(negIdx);
                            if (uf == null) return EmitPlaceholder(il);
                            if (mn == "Stfld")
                            {
                                ins = Instruction.Create(OpCodes.Stsfld, uf);
                                il.Append(ins);
                                il.Append(Instruction.Create(OpCodes.Pop));
                                return ins;
                            }
                            il.Append(Instruction.Create(OpCodes.Pop));
                            ins = Instruction.Create(mn == "Ldflda" ? OpCodes.Ldsflda : OpCodes.Ldsfld, uf);
                            il.Append(ins);
                            return ins;
                        }

                        if (!VmStatics.TryGetValue(negIdx, out var vf))
                        {
                            problems.Add($"[{d.Index}] {mn} 找不到 VM 静态字段 [{negIdx}] 的合成字段");
                            return EmitPlaceholder(il);
                        }
                        OpCodeTable.TryGet(mn, out var vop);
                        ins = Instruction.Create(vop, vf);
                        break;
                    }
                    var fr = FieldOf(d.Operand);
                    if (fr == null)
                    {
                        if (NewFields.TryGetValue(d.Operand, out var acc))
                        {
                            var target = mn switch
                            {
                                "Ldfld" => acc.GetInstance,
                                "Stfld" => acc.SetInstance,
                                "Ldsfld" => acc.GetStatic,
                                "Stsfld" => acc.SetStatic,
                                _ => null,
                            };
                            if (target == null)
                            {
                                problems.Add($"[{d.Index}] {mn} 新增字段不支持取地址形式");
                                return EmitPlaceholder(il);
                            }
                            ins = Instruction.Create(OpCodes.Call, target);
                            break;
                        }
                        problems.Add($"[{d.Index}] {mn} 解析不到 field#{d.Operand}");
                        return EmitPlaceholder(il);
                    }
                    OpCodeTable.TryGet(mn, out var fop);
                    ins = Instruction.Create(fop, fr);
                    break;
                }

            case "Ldtype":
                {
                    var fromHandle = _src.FindMethod("System.Type, mscorlib", "GetTypeFromHandle", 1);
                    if (fromHandle is null)
                    {
                        problems.Add($"[{d.Index}] Ldtype 无法解析 Type.GetTypeFromHandle");
                        return EmitPlaceholder(il);
                    }
                    il.Append(Instruction.Create(OpCodes.Ldtoken, TypeOf(d.Operand, problems)));
                    ins = Instruction.Create(OpCodes.Call, _module.ImportReference(fromHandle));
                    break;
                }
            case "Castclass":
            case "Isinst":
            case "Box":
            case "Unbox":
            case "Unbox_Any":
            case "Newarr":
            case "Initobj":
            case "Ldobj":
            case "Stobj":
            case "Cpobj":
            case "Constrained":
            case "Sizeof":
            case "Mkrefany":
            case "Refanyval":
            case "Ldelem_Any":
            case "Stelem_Any":
            case "Ldelema":
            case "Ldtoken":
                {
                    if (mn is "Cpobj" or "Mkrefany" or "Refanyval")
                        problems.Add($"[{d.Index}] VM 不支持助记符 {mn}");
                    OpCodeTable.TryGet(mn, out var top);
                    ins = Instruction.Create(top, TypeOf(d.Operand, problems));
                    break;
                }

            case "Br":
            case "Brfalse":
            case "Brtrue":
            case "Beq":
            case "Bge":
            case "Bgt":
            case "Ble":
            case "Blt":
            case "Bne_Un":
            case "Bge_Un":
            case "Bgt_Un":
            case "Ble_Un":
            case "Blt_Un":
                {
                    OpCodeTable.TryGet(mn, out var bop);
                    ins = Instruction.Create(bop, Instruction.Create(OpCodes.Nop));
                    il.Append(ins);
                    pending.Add((ins, d.Index + d.Operand));
                    return ins;
                }
            case "Leave":
                {
                    ins = Instruction.Create(OpCodes.Leave, Instruction.Create(OpCodes.Nop));
                    il.Append(ins);
                    pending.Add((ins, d.Operand));
                    return ins;
                }
            case "Switch":
                {
                    ins = Instruction.Create(OpCodes.Switch, []);
                    il.Append(ins);
                    pendingSwitch.Add((ins, d.SwitchTargets));
                    return ins;
                }

            default:
                {
                    if (!OpCodeTable.TryGet(mn, out var op))
                    {
                        problems.Add($"[{d.Index}] 无法映射到 CIL 的助记符 {mn}");
                        return EmitPlaceholder(il);
                    }
                    if (op.OperandType != OperandType.InlineNone)
                    {
                        problems.Add($"[{d.Index}] {mn} 需要操作数但未处理（{op.OperandType}）");
                        return EmitPlaceholder(il);
                    }
                    if (mn is "Endfilter" or "Tail") problems.Add($"[{d.Index}] VM 不支持助记符 {mn}");
                    ins = Instruction.Create(op);
                    break;
                }
        }

        il.Append(ins);
        return ins;
    }

    private static Instruction EmitPlaceholder(ILProcessor il)
    {
        var nop = Instruction.Create(OpCodes.Nop);
        il.Append(nop);
        return nop;
    }

    private static Instruction ArgAccess(OpCode op, int index, MethodDefinition method, List<string> problems)
    {
        if (index < 0) return Instruction.Create(OpCodes.Ldnull);
        if (method.HasThis)
        {
            if (index == 0) return Instruction.Create(op, method.Body.ThisParameter);
            index--;
        }
        if (index < method.Parameters.Count)
            return Instruction.Create(op, method.Parameters[index]);
        problems.Add($"参数索引超出方法签名: {index}");
        return Instruction.Create(OpCodes.Ldnull);
    }

    private static TypeReference?[] ArgTypes(MethodDefinition m)
    {
        var list = new List<TypeReference?>();
        if (m.HasThis) list.Add(m.DeclaringType);
        foreach (var p in m.Parameters) list.Add(p.ParameterType);
        return [.. list];
    }

    private static Instruction LocalAccess(OpCode op, int index, MethodBody body)
    {
        if (index >= 0 && index < body.Variables.Count)
            return Instruction.Create(op, body.Variables[index]);
        return Instruction.Create(OpCodes.Nop);
    }
}
