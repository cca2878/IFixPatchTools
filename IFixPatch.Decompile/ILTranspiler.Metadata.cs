using IFixPatch.Core;
using Mono.Cecil;

namespace IFixPatch.Decompile;

public sealed partial class ILTranspiler
{
    private readonly Dictionary<int, bool> _isDelegateCtorCache = [];

    // ---------- 引用解析 ----------

    private TypeReference? Import(string aqn) => _aqn.Resolve(aqn);

    private TypeReference TypeOf(int externTypeId, List<string>? problems = null)
    {
        if (externTypeId < 0 && Storeys.TryGetValue(~externTypeId, out var storey)) return storey.Type;
        var aqn = externTypeId >= 0 && externTypeId < _p.ExternTypes.Count ? _p.ExternTypes[externTypeId] : null;
        var type = aqn is null ? null : Import(aqn);
        if (type is null && problems is not null) problems.Add("无法解析类型操作数: " + (aqn ?? $"type#{externTypeId}"));
        return type ?? _object;
    }

    private MethodReference? MethodOf(int externMethodId)
    {
        if (externMethodId < 0 || externMethodId >= _p.ExternMethods.Count) return null;
        return ResolveMethod(_p.ExternMethods[externMethodId]);
    }

    private MethodReference? ResolveMethod(ExternMethodSig sig)
    {
        var aqn = sig.DeclaringTypeId >= 0 && sig.DeclaringTypeId < _p.ExternTypes.Count
            ? _p.ExternTypes[sig.DeclaringTypeId] : null;
        if (aqn == null) return null;
        // 按参数类型选重载：补丁存了参数类型，只按个数匹配会选错（如 List<T> 的两个单参 ctor）
        var declRef = Import(aqn);
        // 递归替换：参数类型可能是 IEnumerable<T> 这类嵌套形态，只替换顶层不够。
        // 方法实参也已序列化在签名中；重载选择必须使用闭合后的参数类型。
        var methodArguments = sig.IsGenericInstance ? sig.GenericArgTypeIds.Select(id => TypeOf(id)).ToArray() : null;
        string Render(TypeReference t)
            => TypeSignatureKey(Concretize(t, declRef as GenericInstanceType, methodArguments) ?? t);
        var expected = sig.Params
            .Select(pr => pr.IsGeneric ? null
                : (pr.TypeId >= 0 && pr.TypeId < _p.ExternTypes.Count
                    ? Import(_p.ExternTypes[pr.TypeId]) is { } type ? TypeSignatureKey(type) : null : null))
            .ToList();
        if (sig.Params.Select((parameter, index) => !parameter.IsGeneric && expected[index] == null).Any(missing => missing))
        {
            _analysisProblems.Add("无法解析外部方法参数类型: " + aqn + "::" + sig.Name);
            return null;
        }
        var arity = sig.IsGenericInstance ? sig.GenericArgTypeIds.Count : 0;
        // 与 IFix 加载器（FileVirtualMachineBuilder.readMethod）一致：按 GetMethods 顺序取第一个匹配。
        // IL2CPP 的 GetMethods 按元数据定义顺序返回，Cecil 的 Methods 保留同一顺序；
        // 只差返回类型的重载（如多个 op_Implicit）在运行时同样绑定到先声明者。
        var md = _src.FindType(aqn)?.Methods.FirstOrDefault(method => method.Name == sig.Name &&
            method.Parameters.Count == sig.Params.Count && method.GenericParameters.Count == arity &&
            method.Parameters.Select((parameter, index) => sig.Params[index].IsGeneric
                ? ExpandMethodGenericTokens(sig.Params[index].GenericName, method) is { } name &&
                    GenericSignatureName(parameter.ParameterType, declRef as GenericInstanceType) == name
                : Render(parameter.ParameterType) == expected[index]).All(matches => matches));
        if (md == null) return null;

        try
        {
            MethodReference imported = _module.ImportReference(md);
            CorrectValueTypeFlags(imported.ReturnType);
            foreach (var parameter in imported.Parameters) CorrectValueTypeFlags(parameter.ParameterType);
            // 声明类型是构造泛型（如 Dictionary<string,int>）时，必须把方法引用重建到
            // GenericInstanceType 上；否则引用挂在开放定义上，反编译会漏出 TKey/!0。
            if (Import(aqn) is GenericInstanceType git)
                imported = MakeHostInstanceGeneric(imported, git);

            // 泛型方法实例（如 EventExtension.Call<T>）：必须补上方法级类型实参，
            // 否则引用停在开放定义上，签名与调用点不符，反编译会报栈失衡。
            if (sig.IsGenericInstance && sig.GenericArgTypeIds.Count > 0)
            {
                var gim = new GenericInstanceMethod(imported);
                foreach (var argId in sig.GenericArgTypeIds) gim.GenericArguments.Add(TypeOf(argId));
                imported = gim;
            }
            return imported;
        }
        catch { return null; }
    }

    private static string TypeSignatureKey(TypeReference type)
        => type switch
        {
            GenericInstanceType generic => TypeSignatureKey(generic.ElementType) + "<" +
                string.Join(",", generic.GenericArguments.Select(TypeSignatureKey)) + ">",
            ArrayType array => TypeSignatureKey(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]",
            ByReferenceType reference => TypeSignatureKey(reference.ElementType) + "&",
            PointerType pointer => TypeSignatureKey(pointer.ElementType) + "*",
            _ => DefinitionKey(type)
        };

    // CLR 的类型身份在程序集绑定之后才确定：签名里的 AssemblyRef 版本可以与绑定到的文件不同
    // （Il2Cpp DummyDll 的 mscorlib 自身是 4.0.0.0，其签名中的基元类型却引用 mscorlib 2.0.0.0）。
    // 因此比较绑定后的定义；无法绑定的引用保留字面身份，证明不了相同即视为不同。
    private static string DefinitionKey(TypeReference type)
    {
        TypeDefinition? definition = null;
        if (type is not GenericParameter and not TypeSpecification)
        {
            try { definition = type.Resolve(); }
            catch (AssemblyResolutionException) { }
        }
        return definition is not null
            ? definition.FullName + "@" + definition.Module.Assembly.Name.FullName
            : type.FullName + "@" + (type.Scope is ModuleDefinition module
                ? module.Assembly.Name.FullName : type.Scope.ToString());
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"!!(\d+)")]
    private static partial System.Text.RegularExpressions.Regex MethodGenericParameterToken();

    // 补丁中的方法泛型参数可写作名字或位置令牌 !!N；加载器先把 !!N 换成候选方法第 N 个泛型参数的名字再比较。
    // 位置超出候选方法的泛型参数个数时该候选不匹配。
    private static string? ExpandMethodGenericTokens(string? serialized, MethodDefinition method)
    {
        if (serialized is null) return null;
        var outOfRange = false;
        var expanded = MethodGenericParameterToken().Replace(serialized, match =>
        {
            if (int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var position) &&
                position < method.GenericParameters.Count)
                return method.GenericParameters[position].Name;
            outOfRange = true;
            return match.Value;
        });
        return outOfRange ? null : expanded;
    }

    // IFix stores method type parameters by name and composite shapes without assembly names.
    // Keep those shapes during overload matching; a generic parameter is not a wildcard.
    private string GenericSignatureName(TypeReference type, GenericInstanceType? declaringType)
        => type switch
        {
            GenericParameter parameter when parameter.Type == GenericParameterType.Method => parameter.Name,
            GenericParameter parameter => Concretize(parameter, declaringType, null) is { } concrete
                ? GenericSignatureName(concrete, null) : parameter.Name,
            ArrayType array => GenericSignatureName(array.ElementType, declaringType) + "[" + new string(',', array.Rank - 1) + "]",
            ByReferenceType reference => GenericSignatureName(reference.ElementType, declaringType) + "&",
            PointerType pointer => GenericSignatureName(pointer.ElementType, declaringType) + "*",
            GenericInstanceType generic => generic.ElementType.FullName.Replace('/', '+') + "[" +
                string.Join(",", generic.GenericArguments.Select(argument => GenericSignatureName(argument, declaringType))) + "]",
            _ => type.FullName.Replace('/', '+')
        };

    /// <summary>把成员引用的宿主换成构造泛型实例（Cecil 的标准做法）。</summary>
    private static MethodReference MakeHostInstanceGeneric(MethodReference self, GenericInstanceType host)
    {
        var r = new MethodReference(self.Name, self.ReturnType, host)
        {
            HasThis = self.HasThis,
            ExplicitThis = self.ExplicitThis,
            CallingConvention = self.CallingConvention,
        };
        foreach (var p in self.Parameters)
            r.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
        foreach (var gp in self.GenericParameters)
            r.GenericParameters.Add(new GenericParameter(gp.Name, r));
        return r;
    }

    private FieldReference? FieldOf(int fieldId)
    {
        if (fieldId < 0 || fieldId >= _p.Fields.Count) return null;
        var f = _p.Fields[fieldId];
        var aqn = f.DeclaringTypeId >= 0 && f.DeclaringTypeId < _p.ExternTypes.Count
            ? _p.ExternTypes[f.DeclaringTypeId] : null;
        if (aqn == null) return null;
        var fd = _src.FindField(aqn, f.Name);
        if (fd == null) return null;
        try
        {
            var imported = _module.ImportReference(fd);
            CorrectValueTypeFlags(imported.FieldType);
            if (Import(aqn) is GenericInstanceType git)
                imported = new FieldReference(imported.Name, imported.FieldType, git);
            return imported;
        }
        catch { return null; }
    }

    /// <summary>
    /// 推断侧的字段类型：字段引用为 IL 发射保留开放签名（<c>List&lt;T&gt;.Item</c> 的 <c>!0</c>），
    /// 这里按宿主的构造泛型实参具体化后再交给类型推断。
    /// </summary>
    private TypeReference? FieldTypeOf(int fieldId)
    {
        var fr = FieldOf(fieldId);
        if (fr == null) return null;
        return ImportOrNull(Concretize(fr.FieldType, fr.DeclaringType as GenericInstanceType, null));
    }

    /// <summary>导入到合成模块；具体化失败（含未消解的泛型形参）时返回 null，交由上层退化为 object。</summary>
    private TypeReference? ImportOrNull(TypeReference? t)
    {
        if (t == null) return null;
        try
        {
            if (t.ContainsGenericParameter || t is not TypeSpecification && t.Resolve() is { HasGenericParameters: true })
            {
                _analysisProblems.Add("类型推断缺少泛型实参: " + t.FullName);
                return null;
            }
            return CorrectValueTypeFlags(_module.ImportReference(t));
        }
        catch { _analysisProblems.Add("无法导入推断类型: " + t.FullName); return null; }
    }

    /// <summary>
    /// 按绑定后的定义改正导入引用的值类型标记。DummyDll 的签名可能把枚举或结构体编码为 CLASS，
    /// Cecil 导入时照抄该标记，求值栈推断与发射的签名都会把它当作引用类型。
    /// 只改导入到合成模块的引用（导入时新建、归本模块所有），不改动元数据源中的对象。
    /// </summary>
    private TypeReference CorrectValueTypeFlags(TypeReference type)
    {
        switch (type)
        {
            case GenericInstanceType generic:
                CorrectValueTypeFlags(generic.ElementType);
                foreach (var argument in generic.GenericArguments) CorrectValueTypeFlags(argument);
                break;
            case TypeSpecification specification:
                CorrectValueTypeFlags(specification.ElementType);
                break;
            case GenericParameter or TypeDefinition:
                break;
            default:
                if (type.IsValueType || type.Module != _module) break;
                try { if (type.Resolve() is { IsValueType: true }) type.IsValueType = true; }
                catch (AssemblyResolutionException) { }
                break;
        }
        return type;
    }

    // ---------- 泛型具体化 ----------

    /// <summary>
    /// 把签名里的泛型形参按调用现场的实参具体化：类级形参（<c>!N</c>）取自声明类型的
    /// <see cref="GenericInstanceType"/>，方法级形参（<c>!!N</c>）取自 <see cref="GenericInstanceMethod"/>。
    /// Cecil 的 <c>GenericParameter.Type</c> 区分这两类，只看 <c>Position</c> 会把 <c>!!0</c>
    /// 错当成类的第一个类型实参。
    ///
    /// 只用于**类型推断**。IL 发射必须保留开放形态——CIL 本来就把成员引用挂在构造泛型宿主上、
    /// 签名里留 <c>!N</c>，改成具体类型反而不合法。但把 <c>!1</c> 当作某个局部变量的类型毫无意义，
    /// 推断侧必须具体化，取不到就返回 null 退化为 object。
    /// </summary>
    private TypeReference? Concretize(TypeReference? t, GenericInstanceType? classArgs,
        IList<TypeReference>? methodArgs)
    {
        switch (t)
        {
            case null:
                return null;
            case GenericParameter gp:
                {
                    var src = gp.Type == GenericParameterType.Method
                        ? methodArgs
                        : classArgs?.GenericArguments;
                    if (src != null && gp.Position < src.Count) return src[gp.Position];
                    _analysisProblems.Add("类型推断缺少泛型实参: " + gp.FullName);
                    return null;
                }
            case GenericInstanceType git:
                {
                    var r = new GenericInstanceType(git.ElementType);
                    foreach (var a in git.GenericArguments)
                    {
                        var c = Concretize(a, classArgs, methodArgs);
                        if (c == null) return null;
                        r.GenericArguments.Add(c);
                    }
                    return r;
                }
            case ArrayType at:
                {
                    var el = Concretize(at.ElementType, classArgs, methodArgs);
                    return el == null ? null : new ArrayType(el, at.Rank);
                }
            case ByReferenceType brt:
                {
                    var el = Concretize(brt.ElementType, classArgs, methodArgs);
                    return el == null ? null : new ByReferenceType(el);
                }
            case PointerType pt:
                {
                    var el = Concretize(pt.ElementType, classArgs, methodArgs);
                    return el == null ? null : new PointerType(el);
                }
            default:
                return t;
        }
    }

    /// <summary>按某个方法引用的宿主/方法实参具体化其签名里的类型。</summary>
    private TypeReference? Concretize(TypeReference? t, MethodReference? mr)
        => Concretize(t, mr?.DeclaringType as GenericInstanceType, (mr as GenericInstanceMethod)?.GenericArguments);

    /// <summary>
    /// 找出「补丁里带方法体、却没有任何引用点」的方法槽。引用点共六类：内部调用、委托创建点、
    /// 修复列表、闭包 ctor / 接口实现槽 / vtable 槽、以及字段表与 VM 静态字段表里的 cctor。
    ///
    /// 这类槽是 IFix 编译时连带序列化进来的死代码（其创建路径本身没被打补丁）。它们的签名
    /// 无法从现有引用点推断，报告中与有引用的方法签名推断失败分别统计。
    /// </summary>
    public List<int> FindOrphanMethods()
    {
        var referenced = new HashSet<int>();

        foreach (var fx in _p.FixList) referenced.Add(fx.MethodId);
        foreach (var a in _p.AnonStoreys)
        {
            referenced.Add(a.CtorId);
            foreach (var itf in a.Interfaces) foreach (var m in itf.MethodIds) referenced.Add(m);
            foreach (var m in a.VTable) referenced.Add(m);
        }
        foreach (var sf in _p.StaticFields) referenced.Add(sf.CctorId);
        foreach (var f in _p.Fields) if (f.IsNew) referenced.Add(f.CctorId);

        foreach (var code in DecodeAll())
        {
            if (code == null) continue;
            for (int k = 0; k < code.Count; k++)
            {
                var d = code[k];
                if (d.Mnemonic is "Call" or "Callvirt") referenced.Add(d.Operand & 0xFFFF);
                else if (d.Mnemonic is "Callvirtvirt" or "Ldvirtftn2")
                    foreach (var target in PatchDispatch.Targets(_p, d.Operand & 0xffff)) referenced.Add(target);
                else if (d.Mnemonic == "Newobj" && k > 0 && code[k - 1].Mnemonic == "Ldc_I4"
                         && IsDelegateCtor(d.Operand & 0xFFFF))
                    referenced.Add(code[k - 1].Operand);
            }
        }

        var orphans = new List<int>();
        for (int id = 0; id < _p.Methods.Count; id++)
            if (!_p.Methods[id].IsEmpty && !referenced.Contains(id)) orphans.Add(id);
        return orphans;
    }

    /// <summary>
    /// 按转译实际路径（<see cref="MethodOf"/>，含按参数类型匹配重载）统计外部方法解析率。
    /// 概览阶段的返回类型探测仅按「名字 + 参数个数」匹配，会将同名同元数重载记为歧义；转译阶段按完整参数类型精确解析。
    /// </summary>
    public (int Resolved, int Total, List<string> Failures) ProbeExternResolution()
    {
        int ok = 0;
        var failures = new List<string>();
        for (int i = 0; i < _p.ExternMethods.Count; i++)
        {
            if (MethodOf(i) != null) { ok++; continue; }
            var sig = _p.ExternMethods[i];
            var aqn = sig.DeclaringTypeId >= 0 && sig.DeclaringTypeId < _p.ExternTypes.Count
                ? DumpCsIndex.NormalizeAqn(_p.ExternTypes[sig.DeclaringTypeId]) : "?";
            if (failures.Count < 8) failures.Add($"extern#{i} {aqn}::{sig.Name}/{sig.Params.Count}");
        }
        return (ok, _p.ExternMethods.Count, failures);
    }

    private bool IsDelegateCtor(int externMethodId)
    {
        if (_isDelegateCtorCache.TryGetValue(externMethodId, out var known)) return known;
        bool ok = false;
        try
        {
            var ctor = MethodOf(externMethodId);
            // 委托 ctor 恒为 .ctor(object, native int)；声明类型派生自 MulticastDelegate/Delegate
            if (ctor is { Name: ".ctor", Parameters.Count: 2 } &&
                ctor.DeclaringType?.Resolve() is { BaseType: not null } td)
                ok = td.BaseType.FullName is "System.MulticastDelegate" or "System.Delegate";
        }
        catch { /* 解析不到就当不是委托 */ }
        return _isDelegateCtorCache[externMethodId] = ok;
    }

    private static string SanitizeName(string n)
    {
        var chars = n.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }
}
