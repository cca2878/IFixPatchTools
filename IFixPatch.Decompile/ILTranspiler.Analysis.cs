using IFixPatch.Core;
using Mono.Cecil;

namespace IFixPatch.Decompile;

public sealed partial class ILTranspiler
{
    private bool[] _retLocked = [];
    private bool[][] _argLocked = [];
    private readonly Dictionary<string, int> _storeyByTypeName = [];
    private readonly Dictionary<int, int> _vmStaticStoreyKind = [];   // vm 下标 → 闭包下标，-1 = 冲突

    /// <summary>内部方法是否有返回值；由 PatchDecompiler 注入（来自 InternalSignatures）。</summary>
    public Func<int, bool> InternalReturnsValue { get; set; } = _ => false;

    /// <summary>
    /// 是否按匿名类的接口槽契约播种签名，默认关闭。
    /// 接口契约可能比方法体推断更宽，例如 IEnumerator.Current 的 object 返回类型。
    /// 此选项不包含 object 虚方法槽映射。
    /// </summary>
    public bool SeedAnonStoreys { get; set; } = false;

    /// <summary>
    /// 被补丁代码真正访问过的闭包字段 (闭包下标, 字段下标)。<c>&lt;&gt;c</c> 这类无捕获闭包的
    /// 字段在补丁里没有任何读写现场，类型无从推断——报告要把它和「推断失败」区分开，
    /// 缺少读写现场时不计入可推断字段的分母。
    /// </summary>
    public HashSet<(int Storey, int Field)> TouchedStoreyFields { get; } = [];

    /// <summary>把已声明好的合成闭包类型登记进来，供接收者→闭包的反查使用。</summary>
    public void RegisterStorey(StoreyDef sd)
    {
        Storeys[sd.Index] = sd;
        _storeyByTypeName[sd.Type.FullName] = sd.Index;
    }

    private TypeDefinition? StoreyType(int idx)
        => Storeys.TryGetValue(idx, out var sd) ? sd.Type : null;

    /// <summary>栈上这个类型是不是某个闭包实例；是则返回闭包下标，否则 -1。</summary>
    private int StoreyOf(TypeReference? t)
        => t != null && _storeyByTypeName.TryGetValue(t.FullName, out var i) ? i : -1;

    private TypeReference? StoreyFieldType(int storey, int field)
        => Storeys.TryGetValue(storey, out var sd) && field >= 0 && field < sd.Fields.Count
            ? sd.Fields[field].FieldType : null;

    private TypeReference? VmStaticType(int idx)
        => VmStatics.TryGetValue(idx, out var f) ? f.FieldType : null;

    /// <summary>
    /// 判定「哪个补丁内部方法属于哪个闭包」，即该方法的 arg0 是哪个闭包实例。三个来源：
    /// <list type="bullet">
    /// <item>补丁元数据：闭包的 ctor / 接口实现槽 / vtable 槽——权威且免费；迭代器闭包全靠这条。</item>
    /// <item>委托创建点：<c>&lt;载入闭包&gt;; Ldc_I4 &lt;methodId&gt;; Newobj &lt;委托&gt;::.ctor</c>
    ///       是 C# 编译器发射 lambda 的固定形态，第三条指令确认是委托 ctor 才采信。</item>
    /// <item>VM 静态字段：<c>&lt;&gt;c</c> 单例存在那里（<c>Newanon i; Stsfld -k</c>），跨方法可见，
    ///       故整体迭代到不动点。</item>
    /// </list>
    /// </summary>
    public void BuildStoreyBindings()
    {
        var dec = DecodeAll();

        for (int i = 0; i < _p.AnonStoreys.Count; i++)
        {
            var a = _p.AnonStoreys[i];
            Bind(a.CtorId, i);
            foreach (var itf in a.Interfaces)
                foreach (var mid in itf.MethodIds) Bind(mid, i);
            foreach (var mid in a.VTable) Bind(mid, i);
        }

        var vmStaticStorey = new Dictionary<int, int>();
        for (int round = 0; round < 4; round++)
        {
            bool changed = false;
            for (int id = 0; id < dec.Length; id++)
            {
                var code = dec[id];
                if (code == null) continue;
                var localStorey = new Dictionary<int, int>();

                for (int k = 0; k < code.Count; k++)
                {
                    var d = code[k];

                    if (d.Mnemonic == "Newanon" && k + 1 < code.Count)
                    {
                        var nx = code[k + 1];
                        if (nx.Mnemonic == "Stloc") localStorey[nx.Operand] = d.Operand;
                        else if (nx.Mnemonic == "Stsfld" && nx.Operand < 0)
                        {
                            int vs = -(nx.Operand + 1);
                            if (!vmStaticStorey.TryGetValue(vs, out var old) || old != d.Operand)
                            { vmStaticStorey[vs] = d.Operand; changed = true; }
                        }
                    }

                    if (d.Mnemonic != "Newobj" || k < 2) continue;
                    if (code[k - 1].Mnemonic != "Ldc_I4") continue;
                    if (!IsDelegateCtor(d.Operand & 0xFFFF)) continue;

                    int recv = code[k - 2].Mnemonic switch
                    {
                        "Ldloc" => localStorey.GetValueOrDefault(code[k - 2].Operand, -1),
                        "Ldsfld" when code[k - 2].Operand < 0
                            => vmStaticStorey.GetValueOrDefault(-(code[k - 2].Operand + 1), -1),
                        "Ldarg" when code[k - 2].Operand == 0 => MethodStorey.GetValueOrDefault(id, -1),
                        _ => -1,
                    };
                    if (recv >= 0 && Bind(code[k - 1].Operand, recv)) changed = true;
                }
            }
            if (!changed) break;
        }

        bool Bind(int methodId, int storey)
        {
            if (methodId < 0 || methodId >= _p.Methods.Count || _p.Methods[methodId].IsEmpty) return false;
            if (storey < 0 || storey >= _p.AnonStoreys.Count) return false;
            if (MethodStorey.TryGetValue(methodId, out var old)) return false;  // 首次绑定为准
            MethodStorey[methodId] = storey;
            return true;
        }
    }

    /// <summary>
    /// 对内部方法的参数/返回类型做不动点迭代。参数类型来自各调用点的实参类型（多点冲突退化为
    /// object），返回类型来自被调方自己 Ret 处的栈顶类型。补丁不存这些签名，只能这样反推。
    /// </summary>
    public (TypeReference?[] Ret, TypeReference?[][] Args) AnalyzeInternalTypes(
        InternalSignatures sigs, Func<int, TypeReference?[]?> knownParams, int rounds = 4)
    {
        int n = _p.Methods.Count;

        // 先按委托契约校正元数：ArgCount 取自 Call 现场的 argc 与 Ldarg 最大下标，
        // 方法体未读取某个参数时可能低估（空方法体直接算成 0 个参数）。
        // IFix 包装委托时恒以 arg0 承接 target 对象，故真实元数 = Invoke 参数数 + 1。
        FixDelegateArities(sigs);

        var ret = new TypeReference?[n];
        var args = new TypeReference?[n][];
        for (int i = 0; i < n; i++) args[i] = new TypeReference?[sigs.ArgCount[i]];

        // 契约锁：接口/委托播种是声明签名（权威），方法体推断只能填补未锁定的槽。
        // 否则 Boolean 与 Int32 这类「IL 栈上同为 I4」的差异会被误判为冲突而退化成 object。
        _retLocked = new bool[n];
        _argLocked = new bool[n][];
        for (int i = 0; i < n; i++) _argLocked[i] = new bool[sigs.ArgCount[i]];

        var decodedCache = DecodeAll();

        // 播种：闭包方法没有 Call 调用点（经 wrapper 走委托），但 IFix 对闭包发射的是
        // `Ldc_I4 <methodId>` 紧跟 `Newobj <委托>::.ctor`，于是委托的 Invoke 签名
        // 提供该方法的参数与返回值契约；还需确认构造目标确为委托且方法槽有效。
        SeedFromDelegateSites(decodedCache, sigs, knownParams, ret, args);
        if (SeedAnonStoreys) SeedFromAnonStoreys(sigs, knownParams, ret, args);

        // 播种：闭包方法的 arg0 就是该闭包实例。这一步是「负数字段操作数按实例寻址」得以成立的前提
        // ——arg0 有了确切的闭包类型，方法体里的 Ldfld -(k+1) 才能定位到具体是哪个闭包的第 k 个字段。
        foreach (var (mid, si) in MethodStorey)
        {
            if (mid < 0 || mid >= n || knownParams(mid) != null) continue;
            if (args[mid].Length == 0) continue;
            var st = StoreyType(si);
            if (st == null) continue;
            args[mid][0] = st;
            _argLocked[mid][0] = true;
        }

        for (int round = 0; round < rounds; round++)
        {
            bool changed = false;
            for (int id = 0; id < n; id++)
            {
                var dec = decodedCache[id];
                if (dec == null || dec.Count == 0) continue;

                var ps = knownParams(id) ?? args[id];
                int localCount = dec[0].Mnemonic == "StackSpace" ? dec[0].Operand >> 16 : 0;
                var obs = new SimObservations();
                Simulate(dec, ps, sigs.ReturnsValue[id], new TypeReference?[localCount], obs,
                    t => t >= 0 && t < n ? ret[t] : null);

                // 返回类型：本方法各 Ret 的栈顶类型
                if (!_retLocked[id])
                    foreach (var rt in obs.RetTypes)
                        if (Merge(ref ret[id], rt)) changed = true;

                // 参数类型：本方法内各内部调用点的实参类型，写给被调方
                foreach (var (target, argTypes) in obs.InternalCalls)
                {
                    if (target < 0 || target >= n || knownParams(target) != null) continue;
                    var slot = args[target];
                    for (int k = 0; k < Math.Min(slot.Length, argTypes.Count); k++)
                        if (!_argLocked[target][k] && Merge(ref slot[k], argTypes[k])) changed = true;
                }

                // 委托目标对象 → 目标方法的 arg0。闭包类的 arg0 已由 MethodStorey 锁定，
                // 这里补的是「目标是原类型实例」的那批（如 new Action(self, Handle)）。
                foreach (var (mid, tt) in obs.DelegateTargets)
                {
                    if (mid < 0 || mid >= n || knownParams(mid) != null) continue;
                    if (args[mid].Length == 0 || _argLocked[mid][0]) continue;
                    if (Merge(ref args[mid][0], tt)) changed = true;
                }

                foreach (var (si, fi, vt) in obs.StoreyStores)
                    if (RefineStoreyField(si, fi, vt)) changed = true;
                foreach (var (vi, si) in obs.VmStaticStoreyStores)
                    if (RefineVmStatic(vi, si)) changed = true;
            }
            if (!changed) break;
        }

        // 闭包 ctor 的形参类型：Newanon 现场按伪调用记进了 args[CtorId]，这里回填到合成 ctor 上，
        // 免得 Newobj 处出现 int→object 的隐式错配（ILSpy 会为此吐 "Expected O, but got I4"）。
        foreach (var sd in Storeys.Values)
        {
            int cid = _p.AnonStoreys[sd.Index].CtorId;
            if (cid < 0 || cid >= n) continue;
            for (int k = 0; k < sd.Ctor.Parameters.Count && k + 1 < args[cid].Length; k++)
                if (args[cid][k + 1] is { } t) sd.Ctor.Parameters[k].ParameterType = t;
        }
        return (ret, args);
    }

    private void SeedFromAnonStoreys(InternalSignatures sigs,
        Func<int, TypeReference?[]?> knownParams, TypeReference?[] ret, TypeReference?[][] args)
    {
        foreach (var storey in _p.AnonStoreys)
        {
            foreach (var itf in storey.Interfaces)
            {
                var aqn = itf.TypeId >= 0 && itf.TypeId < _p.ExternTypes.Count
                    ? _p.ExternTypes[itf.TypeId] : null;
                if (aqn == null) continue;
                var decls = _src.FindDeclaredInstanceMethods(aqn);
                if (decls == null) continue;

                var gi = Import(aqn) as GenericInstanceType;
                for (int k = 0; k < Math.Min(decls.Count, itf.MethodIds.Count); k++)
                    SeedOne(sigs, knownParams, ret, args, itf.MethodIds[k], decls[k], gi);
            }
        }
    }

    private void SeedOne(InternalSignatures sigs, Func<int, TypeReference?[]?> knownParams,
        TypeReference?[] ret, TypeReference?[][] args, int target,
        MethodDefinition model, GenericInstanceType? gi)
    {
        if (target < 0 || target >= ret.Length || knownParams(target) != null) return;

        TypeReference? Subst(TypeReference t) => ImportOrNull(Concretize(t, gi, null));

        try
        {
            if (model.ReturnType.FullName != "System.Void")
                Merge(ref ret[target], Subst(model.ReturnType));

            var slot = args[target];
            int offset = sigs.ArgCount[target] - model.Parameters.Count;
            if (offset != 1) return;
            for (int i = 0; i < model.Parameters.Count; i++)
            {
                int pos = offset + i;
                if (pos >= 0 && pos < slot.Length)
                {
                    var pt = Subst(model.Parameters[i].ParameterType);
                    if (pt == null) continue;
                    slot[pos] = pt;
                    _argLocked[target][pos] = true;
                }
            }
        }
        catch { /* 引用导入失败就跳过这一条播种 */ }
    }

    private void FixDelegateArities(InternalSignatures sigs)
    {
        foreach (var code in DecodeAll())
        {
            if (code == null) continue;
            for (int k = 1; k < code.Count; k++)
            {
                if (code[k].Mnemonic != "Newobj" || code[k - 1].Mnemonic != "Ldc_I4") continue;
                int target = code[k - 1].Operand;
                if (target < 0 || target >= sigs.ArgCount.Length) continue;
                if (!IsDelegateCtor(code[k].Operand & 0xFFFF)) continue;

                var ctor = MethodOf(code[k].Operand & 0xFFFF);
                MethodDefinition? invoke = null;
                try { invoke = ctor?.DeclaringType?.Resolve()?.Methods.FirstOrDefault(x => x.Name == "Invoke"); }
                catch { }
                if (invoke == null)
                {
                    _analysisProblems.Add("委托元数据缺少 Invoke 方法: " + ctor!.DeclaringType.FullName);
                    continue;
                }
                sigs.ArgCount[target] = Math.Max(sigs.ArgCount[target], invoke.Parameters.Count + 1);
            }
        }
    }

    private void SeedFromDelegateSites(List<Decoded>?[] decodedCache, InternalSignatures sigs,
        Func<int, TypeReference?[]?> knownParams, TypeReference?[] ret, TypeReference?[][] args)
    {
        for (int id = 0; id < decodedCache.Length; id++)
        {
            var dec = decodedCache[id];
            if (dec == null) continue;
            for (int k = 0; k + 1 < dec.Count; k++)
            {
                if (dec[k].Mnemonic != "Ldc_I4" || dec[k + 1].Mnemonic != "Newobj") continue;
                int target = dec[k].Operand;
                if (target < 0 || target >= ret.Length || knownParams(target) != null) continue;

                var ctor = MethodOf(dec[k + 1].Operand & 0xFFFF);
                var declType = ctor?.DeclaringType;
                if (declType == null) continue;

                TypeDefinition? td = null;
                try { td = declType.Resolve(); } catch { }
                if (td?.BaseType == null) continue;
                if (td.BaseType.FullName is not ("System.MulticastDelegate" or "System.Delegate")) continue;

                var invoke = td.Methods.FirstOrDefault(x => x.Name == "Invoke");
                if (invoke == null) continue;

                TypeReference? Subst(TypeReference t)
                    => ImportOrNull(Concretize(t, declType as GenericInstanceType, null));

                if (invoke.ReturnType.FullName != "System.Void" && Subst(invoke.ReturnType) is { } rt0)
                { ret[target] = rt0; _retLocked[target] = true; }

                var slot = args[target];
                int offset = sigs.ArgCount[target] - invoke.Parameters.Count;
                if (offset is < 0 or > 1)
                {
                    _analysisProblems.Add("委托目标签名与 Invoke 参数不兼容: method#" + target);
                    continue;
                }
                for (int i = 0; i < invoke.Parameters.Count; i++)
                {
                    int pos = offset + i;
                    if (pos >= 0 && pos < slot.Length)
                    {
                        var pt = Subst(invoke.Parameters[i].ParameterType);
                        if (pt == null) continue;
                        slot[pos] = pt;
                        _argLocked[target][pos] = true;
                    }
                }
            }
        }
    }

    private enum StackKind { Other, I4, I8, F }

    private StackKind KindOf(TypeReference? t)
    {
        if (t == null) return StackKind.Other;
        switch (t.MetadataType)
        {
            case MetadataType.Boolean:
            case MetadataType.Char:
            case MetadataType.SByte:
            case MetadataType.Byte:
            case MetadataType.Int16:
            case MetadataType.UInt16:
            case MetadataType.Int32:
            case MetadataType.UInt32:
                return StackKind.I4;
            case MetadataType.Int64:
            case MetadataType.UInt64:
                return StackKind.I8;
            case MetadataType.Single:
            case MetadataType.Double:
                return StackKind.F;
            case MetadataType.ValueType:
                try
                {
                    var definition = t.Resolve();
                    if (definition == null) _analysisProblems.Add("无法解析值类型: " + t.FullName);
                    if (definition is { IsEnum: true } td)
                    {
                        var underlying = td.Fields.FirstOrDefault(f => !f.IsStatic)?.FieldType;
                        if (underlying == null) _analysisProblems.Add("枚举缺少底层值字段: " + t.FullName);
                        return underlying == null ? StackKind.Other : KindOf(underlying);
                    }
                }
                catch { _analysisProblems.Add("无法解析值类型: " + t.FullName); }
                return StackKind.Other;
            default:
                return StackKind.Other;
        }
    }

    private TypeReference? UnifySameKind(TypeReference a, TypeReference b)
    {
        var ka = KindOf(a);
        if (ka == StackKind.Other || ka != KindOf(b)) return null;
        var canon = ka switch { StackKind.I4 => _int32, StackKind.I8 => _int64, _ => _double };
        if (a.FullName == canon.FullName) return b;
        if (b.FullName == canon.FullName) return a;
        return canon;
    }

    private TypeReference? CommonBase(TypeReference a, TypeReference b)
    {
        if (a.IsValueType || b.IsValueType || a.IsArray || b.IsArray) return null;
        try
        {
            var chain = new List<TypeReference>();
            for (TypeReference? t = a; t != null;)
            {
                chain.Add(t);
                var td = t.Resolve();
                if (td == null) _analysisProblems.Add("无法解析引用类型的基类链: " + t.FullName);
                if (td?.BaseType == null) break;
                t = td.BaseType;
            }
            var names = chain.Select(x => x.FullName).ToHashSet();
            for (TypeReference? t = b; t != null;)
            {
                if (names.Contains(t.FullName))
                    return t.FullName == _object.FullName ? null : ImportOrNull(t);
                var td = t.Resolve();
                if (td == null) _analysisProblems.Add("无法解析引用类型的基类链: " + t.FullName);
                if (td?.BaseType == null) break;
                t = td.BaseType;
            }
        }
        catch { _analysisProblems.Add("无法解析引用类型的基类链: " + a.FullName + " / " + b.FullName); }
        return null;
    }

    private bool Merge(ref TypeReference? slot, TypeReference? seen)
    {
        if (seen == null) return false;
        if (seen.FullName == _object.FullName) return false;
        if (slot == null) { slot = seen; return true; }
        if (slot.FullName == seen.FullName) return false;
        if (slot.FullName == _object.FullName) return false;
        var unified = UnifySameKind(slot, seen) ?? CommonBase(slot, seen);
        if (unified != null)
        {
            if (unified.FullName == slot.FullName) return false;
            slot = unified;
            return true;
        }
        if (slot.IsValueType || seen.IsValueType)
            _analysisProblems.Add("类型观测包含不兼容的值类型: " + slot.FullName + " / " + seen.FullName);
        slot = _object;
        return true;
    }

    private bool RefineStoreyField(int storey, int field, TypeReference? seen)
    {
        if (seen == null || seen.FullName == _object.FullName) return false;
        if (!Storeys.TryGetValue(storey, out var sd)) return false;
        if (field < 0 || field >= sd.Fields.Count || sd.Locked[field]) return false;
        if (!Merge(ref sd.Observed[field], seen)) return false;
        sd.Fields[field].FieldType = sd.Observed[field] ?? _object;
        return true;
    }

    private bool RefineVmStatic(int vmIndex, int storey)
    {
        if (!VmStatics.TryGetValue(vmIndex, out var fd)) return false;
        if (_vmStaticStoreyKind.TryGetValue(vmIndex, out var old))
        {
            if (old == storey || old < 0) return false;
            _vmStaticStoreyKind[vmIndex] = -1;
            fd.FieldType = _object;
            return true;
        }
        var st = StoreyType(storey);
        if (st == null) return false;
        if (fd.FieldType.FullName != _object.FullName)
        {
            _analysisProblems.Add("VM 静态字段声明类型与匿名对象不兼容: " + fd.FieldType.FullName);
            return false;
        }
        _vmStaticStoreyKind[vmIndex] = storey;
        fd.FieldType = st;
        return true;
    }

    private sealed class SimObservations
    {
        public List<TypeReference?> RetTypes = [];
        public List<(int TargetId, List<TypeReference?> Args)> InternalCalls = [];
        public Dictionary<int, int> FieldSiteStorey = [];
        public Dictionary<int, int> VirtualSiteStorey = [];
        public List<(int Storey, int Field, TypeReference? Value)> StoreyStores = [];
        public List<(int VmIndex, int Storey)> VmStaticStoreyStores = [];
        public List<(int MethodId, TypeReference? Target)> DelegateTargets = [];
        public List<string> Problems = [];
    }

    private void SimulateForLocals(List<Decoded> decoded, MethodDefinition method,
        TypeReference?[] localTypes, SimObservations? obs = null)
        => Simulate(decoded, ArgTypes(method), method.ReturnType.FullName != "System.Void", localTypes, obs,
            id => InternalStubs.TryGetValue(id, out var m) && m.ReturnType.FullName != "System.Void"
                ? m.ReturnType
                : null);

    /// <summary>
    /// 带类型的求值栈模拟。用途有两个：推断局部变量类型，以及采集内部调用点的实参类型
    /// （补丁不存内部方法签名，只能从调用现场反推）。遇到不确定就放 null。
    /// </summary>
    private void Simulate(List<Decoded> decoded, TypeReference?[] paramTypes, bool returnsValue,
        TypeReference?[] localTypes, SimObservations? obs, Func<int, TypeReference?> internalReturnType)
    {
        var stack = new List<TypeReference?>();
        var prov = new List<int>();
        int lastProv = -1;
        void Push(TypeReference? t, int p = -1) { stack.Add(t); prov.Add(p); }
        TypeReference? Pop()
        {
            if (stack.Count == 0) { lastProv = -1; return null; }
            var t = stack[^1];
            lastProv = prov[^1];
            stack.RemoveAt(stack.Count - 1);
            prov.RemoveAt(prov.Count - 1);
            return t;
        }
        void PopN(int n) { for (int i = 0; i < n; i++) Pop(); }

        var declared = new Dictionary<int, TypeReference>();
        void Declare(int slot, TypeReference? t)
        {
            if (slot < 0 || slot >= localTypes.Length || t == null) return;
            if (t.FullName == _object.FullName) return;
            if (!declared.ContainsKey(slot)) declared[slot] = t;
        }

        void HarvestCall(MethodReference? mr, List<(TypeReference? T, int P)> pushed, bool isNewobj)
        {
            if (mr == null) return;
            bool hasThis = !isNewobj && mr.HasThis;
            for (int i = 0; i < pushed.Count; i++)
            {
                int slot = pushed[i].P;
                if (slot < 0) continue;
                if (hasThis && i == 0) { Declare(slot, ImportOrNull(mr.DeclaringType)); continue; }
                int pi = hasThis ? i - 1 : i;
                if (pi < 0 || pi >= mr.Parameters.Count) continue;
                if (mr.Parameters[pi].ParameterType is ByReferenceType brt)
                    Declare(slot, ImportOrNull(Concretize(brt.ElementType, mr)));
            }
        }

        List<(TypeReference? T, int P)> PopArgs(int n)
        {
            var got = new List<(TypeReference? T, int P)>();
            for (int i = 0; i < n; i++) { var t = Pop(); got.Add((t, lastProv)); }
            got.Reverse();
            return got;
        }

        var snapshots = new Dictionary<int, (List<TypeReference?> Stack, List<int> Prov)>();
        void MarkTarget(int target)
        {
            if (target >= 0 && !snapshots.ContainsKey(target))
                snapshots[target] = ([.. stack], [.. prov]);
        }
        bool afterUnconditional = false;
        Decoded? prevDecoded = null;

        foreach (var d in decoded)
        {
            if (afterUnconditional && snapshots.TryGetValue(d.Index, out var snap))
            {
                stack.Clear();
                stack.AddRange(snap.Stack);
                prov.Clear();
                prov.AddRange(snap.Prov);
            }
            else if (snapshots.TryGetValue(d.Index, out var incoming) && incoming.Stack.Count == stack.Count)
                for (var index = 0; index < stack.Count; index++)
                {
                    var merged = stack[index];
                    Merge(ref merged, incoming.Stack[index]);
                    stack[index] = merged;
                    if (prov[index] != incoming.Prov[index]) prov[index] = -1;
                }
            afterUnconditional = false;

            switch (d.Mnemonic)
            {
                case "StackSpace": break;
                case "Ldarg":
                    Push(d.Operand >= 0 && d.Operand < paramTypes.Length
                        ? paramTypes[d.Operand] : null);
                    break;
                case "Ldarga": Push(_intptr); break;
                case "Starg": Pop(); break;
                case "Ldloc":
                    Push(d.Operand >= 0 && d.Operand < localTypes.Length ? localTypes[d.Operand] : null);
                    break;
                case "Ldloca": Push(_intptr, d.Operand); break;
                case "Stloc":
                    {
                        var t = Pop();
                        if (d.Operand >= 0 && d.Operand < localTypes.Length && !declared.ContainsKey(d.Operand))
                        {
                            var prev = localTypes[d.Operand];
                            if (prev == null) localTypes[d.Operand] = t;
                            else if (t != null && prev.FullName != t.FullName)
                            {
                                var unified = UnifySameKind(prev, t);
                                if (unified == null && (prev.IsValueType || t.IsValueType))
                                    obs?.Problems.Add($"局部变量 {d.Operand} 包含不兼容的值类型: {prev.FullName} / {t.FullName}");
                                localTypes[d.Operand] = unified ?? _object;
                            }
                        }
                        break;
                    }
                case "Ldc_I4": Push(_int32); break;
                case "Ldc_I8": Push(_int64); break;
                case "Ldc_R4": Push(_single); break;
                case "Ldc_R8": Push(_double); break;
                case "Ldstr": Push(_string); break;
                case "Ldnull": Push(_object); break;
                case "Ldtype": Push(_type); break;
                case "Ldtoken": Push(Import("System.RuntimeTypeHandle, mscorlib")); break;
                case "Sizeof": Push(_int32); break;
                case "Ldftn": Push(_intptr); break;
                case "Ldvirtftn": Pop(); Push(_intptr); break;
                case "Localloc": Pop(); Push(_intptr); break;

                case "CallExtern":
                    {
                        var mr = MethodOf(d.Operand & 0xFFFF);
                        HarvestCall(mr, PopArgs(d.Operand >> 16), isNewobj: false);
                        if (mr != null && mr.ReturnType.FullName != "System.Void")
                            Push(ImportOrNull(Concretize(mr.ReturnType, mr)));
                        break;
                    }
                case "Newobj":
                    {
                        var mr = MethodOf(d.Operand & 0xFFFF);
                        var pushed = PopArgs(d.Operand >> 16);
                        HarvestCall(mr, pushed, isNewobj: true);
                        if (obs != null && prevDecoded?.Mnemonic == "Ldc_I4" && pushed.Count == 2 &&
                            IsDelegateCtor(d.Operand & 0xFFFF))
                            obs.DelegateTargets.Add((prevDecoded.Operand, pushed[0].T));
                        Push(mr != null ? ImportOrNull(mr.DeclaringType) : null);
                        break;
                    }
                case "Call":
                case "Callvirt":
                case "Callvirtvirt":
                    {
                        int argc = d.Operand >> 16, target = d.Operand & 0xFFFF;
                        var args = new List<TypeReference?>();
                        for (int k = 0; k < argc; k++) args.Add(Pop());
                        args.Reverse();
                        var receiver = d.Mnemonic == "Callvirtvirt" && args.Count > 0 ? StoreyOf(args[0]) : -1;
                        if (receiver >= 0) obs?.VirtualSiteStorey.TryAdd(d.Index, receiver);
                        var targets = d.Mnemonic == "Callvirtvirt"
                            ? receiver >= 0 && target < _p.AnonStoreys[receiver].VTable.Count
                                ? new[] { _p.AnonStoreys[receiver].VTable[target] }.Where(id => id >= 0).ToArray()
                                : PatchDispatch.Targets(_p, target).ToArray()
                            : [target];
                        TypeReference? resultType = null;
                        foreach (var candidate in targets)
                        {
                            obs?.InternalCalls.Add((candidate, args));
                            Merge(ref resultType, internalReturnType(candidate));
                        }
                        if (resultType != null) Push(resultType);
                        else if (targets.Any(InternalReturnsValue)) Push(null);
                        break;
                    }
                case "Newanon":
                    {
                        var a = d.Operand >= 0 && d.Operand < _p.AnonStoreys.Count
                            ? _p.AnonStoreys[d.Operand] : null;
                        var cargs = new List<TypeReference?>();
                        for (int k = 0; k < (a?.CtorParamNum ?? 0); k++) cargs.Add(Pop());
                        cargs.Reverse();
                        var st = StoreyType(d.Operand);
                        Push(st);
                        if (a != null && obs != null && a.CtorId >= 0)
                        {
                            var full = new List<TypeReference?> { st };
                            full.AddRange(cargs);
                            obs.InternalCalls.Add((a.CtorId, full));
                        }
                        break;
                    }
                case "Ldvirtftn2":
                    Pop();
                    if (stack.Count == 0) obs?.Problems.Add("Ldvirtftn2 缺少接收者");
                    var pointerReceiver = stack.Count > 0 ? StoreyOf(stack[^1]) : -1;
                    if (pointerReceiver >= 0) obs?.VirtualSiteStorey.TryAdd(d.Index, pointerReceiver);
                    Push(_intptr); break;

                case "Ldfld":
                    {
                        var recv = Pop();
                        if (d.Operand >= 0) { Push(FieldTypeOf(d.Operand)); break; }
                        int si = StoreyOf(recv);
                        if (si >= 0)
                        {
                            obs?.FieldSiteStorey.TryAdd(d.Index, si);
                            TouchedStoreyFields.Add((si, -(d.Operand + 1)));
                            Push(StoreyFieldType(si, -(d.Operand + 1)));
                        }
                        else Push(null);
                        break;
                    }
                case "Ldsfld":
                    Push(d.Operand >= 0 ? FieldTypeOf(d.Operand)
                        : VmStaticType(-(d.Operand + 1)));
                    break;
                case "Ldflda":
                    {
                        var recvA = Pop();
                        if (d.Operand < 0)
                        {
                            int si = StoreyOf(recvA);
                            if (si >= 0)
                            {
                                obs?.FieldSiteStorey.TryAdd(d.Index, si);
                                TouchedStoreyFields.Add((si, -(d.Operand + 1)));
                            }
                        }
                        Push(_intptr);
                        break;
                    }
                case "Ldsflda": Push(_intptr); break;
                case "Stfld":
                    {
                        var val = Pop();
                        var recvS = Pop();
                        if (d.Operand < 0)
                        {
                            int si = StoreyOf(recvS);
                            if (si >= 0 && obs != null)
                            {
                                obs.FieldSiteStorey.TryAdd(d.Index, si);
                                obs.StoreyStores.Add((si, -(d.Operand + 1), val));
                                TouchedStoreyFields.Add((si, -(d.Operand + 1)));
                            }
                        }
                        break;
                    }
                case "Stsfld":
                    {
                        var sval = Pop();
                        if (d.Operand < 0 && obs != null)
                        {
                            int si = StoreyOf(sval);
                            if (si >= 0) obs.VmStaticStoreyStores.Add((-(d.Operand + 1), si));
                        }
                        break;
                    }

                case "Box": Pop(); Push(_object); break;
                case "Castclass":
                case "Isinst":
                case "Unbox_Any": Pop(); Push(TypeOf(d.Operand)); break;
                case "Unbox": Pop(); Push(_intptr); break;
                case "Newarr": Pop(); Push(new ArrayType(TypeOf(d.Operand))); break;
                case "Ldlen": Pop(); Push(_int32); break;
                case "Ldobj": Pop(); Declare(lastProv, TypeOf(d.Operand)); Push(TypeOf(d.Operand)); break;
                case "Stobj": Pop(); Pop(); Declare(lastProv, TypeOf(d.Operand)); break;
                case "Initobj": Pop(); Declare(lastProv, TypeOf(d.Operand)); break;
                case "Cpobj": PopN(2); break;
                case "Cpblk":
                case "Initblk": PopN(3); break;

                case "Ldelema": PopN(2); Push(_intptr); break;
                case "Ldelem_Any": PopN(2); Push(TypeOf(d.Operand)); break;
                case "Ldelem_I1":
                case "Ldelem_U1":
                case "Ldelem_I2":
                case "Ldelem_U2":
                case "Ldelem_I4":
                case "Ldelem_U4":
                    {
                        Pop();
                        var arr = Pop();
                        Push(arr is ArrayType at ? ImportOrNull(at.ElementType) ?? _int32 : _int32);
                        break;
                    }
                case "Ldelem_I8":
                    {
                        Pop();
                        var arr = Pop();
                        Push(arr is ArrayType at ? ImportOrNull(at.ElementType) ?? _int64 : _int64);
                        break;
                    }
                case "Ldelem_I": PopN(2); Push(_intptr); break;
                case "Ldelem_R4": PopN(2); Push(_single); break;
                case "Ldelem_R8": PopN(2); Push(_double); break;
                case "Ldelem_Ref":
                    {
                        Pop();
                        var arr = Pop();
                        Push(arr is ArrayType at ? ImportOrNull(at.ElementType) : null);
                        break;
                    }
                case "Ldind_I1":
                case "Ldind_U1":
                case "Ldind_I2":
                case "Ldind_U2":
                case "Ldind_I4":
                case "Ldind_U4":
                    Pop(); Push(_int32); break;
                case "Ldind_I8": Pop(); Push(_int64); break;
                case "Ldind_I": Pop(); Push(_intptr); break;
                case "Ldind_R4": Pop(); Push(_single); break;
                case "Ldind_R8": Pop(); Push(_double); break;
                case "Ldind_Ref": Pop(); Push(null); break;

                case "Dup":
                    if (stack.Count > 0) Push(stack[^1], prov[^1]);
                    else { obs?.Problems.Add("Dup 的求值栈为空"); Push(null); }
                    break;
                case "Pop": Pop(); break;
                case "Ret":
                    if (returnsValue) { var rt = Pop(); obs?.RetTypes.Add(rt); }
                    stack.Clear(); afterUnconditional = true; break;
                case "Throw": Pop(); stack.Clear(); afterUnconditional = true; break;
                case "Rethrow": stack.Clear(); afterUnconditional = true; break;

                case "Ceq":
                case "Cgt":
                case "Cgt_Un":
                case "Clt":
                case "Clt_Un":
                    PopN(2); Push(_int32); break;
                case "Add":
                case "Sub":
                case "Mul":
                case "Div":
                case "Div_Un":
                case "Rem":
                case "Rem_Un":
                case "And":
                case "Or":
                case "Xor":
                case "Shl":
                case "Shr":
                case "Shr_Un":
                case "Add_Ovf":
                case "Add_Ovf_Un":
                case "Mul_Ovf":
                case "Mul_Ovf_Un":
                case "Sub_Ovf":
                case "Sub_Ovf_Un":
                    {
                        var b = Pop(); var a = Pop();
                        bool aKnown = a != null && a.FullName != _object.FullName;
                        Push(aKnown ? a : (b != null && b.FullName != _object.FullName ? b : a ?? b));
                        break;
                    }
                case "Neg": case "Not": break;
                case "Conv_I1":
                case "Conv_U1":
                case "Conv_I2":
                case "Conv_U2":
                case "Conv_I4":
                case "Conv_U4":
                case "Conv_Ovf_I1":
                case "Conv_Ovf_U1":
                case "Conv_Ovf_I2":
                case "Conv_Ovf_U2":
                case "Conv_Ovf_I4":
                case "Conv_Ovf_U4":
                case "Conv_Ovf_I1_Un":
                case "Conv_Ovf_U1_Un":
                case "Conv_Ovf_I2_Un":
                case "Conv_Ovf_U2_Un":
                case "Conv_Ovf_I4_Un":
                case "Conv_Ovf_U4_Un":
                    Pop(); Push(_int32); break;
                case "Conv_I8":
                case "Conv_U8":
                case "Conv_Ovf_I8":
                case "Conv_Ovf_U8":
                case "Conv_Ovf_I8_Un":
                case "Conv_Ovf_U8_Un":
                    Pop(); Push(_int64); break;
                case "Conv_R4": Pop(); Push(_single); break;
                case "Conv_R8": case "Conv_R_Un": Pop(); Push(_double); break;
                case "Conv_I":
                case "Conv_U":
                case "Conv_Ovf_I":
                case "Conv_Ovf_U":
                case "Conv_Ovf_I_Un":
                case "Conv_Ovf_U_Un":
                    Pop(); Push(_intptr); break;

                case "Brfalse":
                case "Brtrue":
                    Pop(); MarkTarget(d.Index + d.Operand); break;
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
                    PopN(2); MarkTarget(d.Index + d.Operand); break;
                case "Switch":
                    Pop(); foreach (var t in d.SwitchTargets) MarkTarget(t); break;
                case "Br":
                    MarkTarget(d.Index + d.Operand); stack.Clear(); afterUnconditional = true; break;
                case "Leave":
                    MarkTarget(d.Operand); stack.Clear(); afterUnconditional = true; break;
                case "Endfinally":
                case "Endfilter":
                    stack.Clear(); afterUnconditional = true; break;

                default:
                    if (d.Mnemonic.StartsWith("Stelem")) PopN(3);
                    else if (d.Mnemonic.StartsWith("Stind")) PopN(2);
                    break;
            }
            prevDecoded = d;
        }

        foreach (var (slot, t) in declared) localTypes[slot] = t;
    }
}
