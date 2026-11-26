using IFixPatch.Core;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Decompile;

public sealed class TranspileResult
{
    public bool Ok;
    public MethodDefinition? Method;
    public List<string> Problems = [];
}

/// <summary>
/// 把补丁方法的 Instr[] 转成 Cecil 方法体，供 ICSharpCode.Decompiler 出 C#。
///
/// 两个设计要点：
/// · 实例方法发射为「静态方法 + 首参是真实声明类型」。这样 Ldarg 0 是类型正确的普通参数，
///   字段访问能对上真实类型，避免合成类型与真实类型不一致导致的反编译劣化。
/// · 补丁不存局部变量类型（StackSpace 只有个数），所以用带类型的栈模拟推断：
///   在 stloc 处取栈顶类型，多次赋值冲突则退化为 object。
/// </summary>
public sealed partial class ILTranspiler
{
    private readonly PatchFile _p;
    private readonly OpCodeMap _map;
    private readonly DummyDllSource _src;
    private readonly ModuleDefinition _module;
    private readonly AqnResolver _aqn;
    private readonly HashSet<string> _analysisProblems = [];
    private readonly TypeReference _object, _int32, _int64, _single, _double, _string, _boolean, _intptr, _type;

    /// <summary>补丁内部方法 id → 合成桩；由 PatchDecompiler 预先声明好，使 Call 可前向引用。</summary>
    public Dictionary<int, MethodDefinition> InternalStubs { get; } = [];

    /// <summary>VM 内静态字段下标 → 合成静态字段（类型来自补丁第 8 节，已知）。</summary>
    public Dictionary<int, FieldDefinition> VmStatics { get; } = [];

    /// <summary>
    /// 一个匿名类/闭包的合成类型。IFix 里这类对象的字段不在原程序集，VM 用「负数字段操作数」
    /// 寻址：<c>Ldfld -(k+1)</c> 取的是<b>栈上那个闭包实例</b>的第 k 个字段，下标按闭包各自从 0 起算。
    /// </summary>
    public sealed class StoreyDef
    {
        public int Index;
        public TypeDefinition Type = null!;
        public MethodDefinition Ctor = null!;
        public List<FieldDefinition> Fields = [];
        /// <summary>补丁元数据已给出确切类型（值类型）的槽，方法体推断不得覆盖。</summary>
        public bool[] Locked = [];
        /// <summary>从 Stfld 现场观测到的字段类型；null = 尚未观测到。</summary>
        public TypeReference?[] Observed = [];
    }

    /// <summary>匿名类下标 → 合成类型。由 PatchDecompiler 在第一遍声明。</summary>
    public Dictionary<int, StoreyDef> Storeys { get; } = [];

    /// <summary>补丁内部方法 id → 它所属的闭包下标（该方法的 arg0 就是这个闭包实例）。</summary>
    public Dictionary<int, int> MethodStorey { get; } = [];

    /// <summary>接收者推不出闭包时的兜底 holder（由 PatchDecompiler 声明），避免与 VM 静态字段混淆。</summary>
    public TypeDefinition? UnresolvedStoreyHolder { get; set; }

    private readonly List<FieldDefinition> _unresolvedStoreyFields = [];

    private FieldDefinition? UnresolvedField(int idx)
    {
        if (UnresolvedStoreyHolder == null || idx < 0 || idx > 255) return null;
        while (_unresolvedStoreyFields.Count <= idx)
        {
            var fd = new FieldDefinition($"f{_unresolvedStoreyFields.Count}",
                FieldAttributes.Public | FieldAttributes.Static, _object);
            UnresolvedStoreyHolder.Fields.Add(fd);
            _unresolvedStoreyFields.Add(fd);
        }
        return _unresolvedStoreyFields[idx];
    }

    /// <summary>
    /// 补丁新增字段（isNew 且原程序集里不存在）的访问器。运行时这些值不在真实字段里，
    /// 而在 NewFieldInfo 的旁表（Dictionary&lt;对象key, Dictionary&lt;字段名, 值&gt;&gt;）里，
    /// 所以呈现为访问器方法而不是静态字段，才不误导读者。
    /// </summary>
    public Dictionary<int, NewFieldAccessors> NewFields { get; } = [];

    public sealed class NewFieldAccessors
    {
        public MethodDefinition GetInstance = null!, SetInstance = null!;
        public MethodDefinition GetStatic = null!, SetStatic = null!;
    }

    public ILTranspiler(PatchFile p, OpCodeMap map, DummyDllSource src, ModuleDefinition module)
    {
        _p = p; _map = map; _src = src; _module = module;
        _aqn = new AqnResolver(src, module);
        var ts = module.TypeSystem;
        _object = ts.Object; _int32 = ts.Int32; _int64 = ts.Int64;
        _single = ts.Single; _double = ts.Double; _string = ts.String;
        _boolean = ts.Boolean; _intptr = ts.IntPtr;
        _type = Import("System.Type, mscorlib") ?? ts.Object;
    }

    internal IReadOnlyList<string> TakeAnalysisProblems()
    {
        var problems = _analysisProblems.ToArray();
        _analysisProblems.Clear();
        return problems;
    }

    // ---------- 指令解码 ----------

    private sealed class Decoded
    {
        public int Index;
        public string Mnemonic = "";
        public int Operand;
        public int Slots = 1;
        public long InlineI8;
        public double InlineR8;
        public List<int> SwitchTargets = [];
    }

    private List<Decoded>?[]? _decodeCache;

    private List<Decoded>?[] DecodeAll()
    {
        if (_decodeCache != null) return _decodeCache;
        var cache = new List<Decoded>?[_p.Methods.Count];
        for (int i = 0; i < _p.Methods.Count; i++)
            if (!_p.Methods[i].IsEmpty) cache[i] = Decode(_p.Methods[i], []);
        return _decodeCache = cache;
    }

    private List<Decoded> Decode(IFixMethod m, List<string> problems)
    {
        var outp = new List<Decoded>();
        int i = 0;
        while (i < m.Code.Count)
        {
            var ins = m.Code[i];
            if (!_map.TryName(ins.Code, out var mn))
            {
                problems.Add($"[{i}] 未知 opcode 值 {ins.Code}");
                return outp;
            }
            var d = new Decoded { Index = i, Mnemonic = mn, Operand = ins.Operand };
            switch (mn)
            {
                case "Ldc_I8":
                case "Ldc_R8":
                    if (i + 1 < m.Code.Count)
                    {
                        var s = m.Code[i + 1];
                        long bits = (uint)s.Code | ((long)s.Operand << 32);
                        d.InlineI8 = bits;
                        d.InlineR8 = BitConverter.Int64BitsToDouble(bits);
                        d.Slots = 2;
                    }
                    break;
                case "Switch":
                    {
                        int n = ins.Operand, slots = (n + 1) >> 1;
                        var t = new List<int>();
                        for (int s = 0; s < slots && i + 1 + s < m.Code.Count; s++)
                        {
                            var sl = m.Code[i + 1 + s];
                            t.Add(sl.Code);
                            if (t.Count < n) t.Add(sl.Operand);
                        }
                        d.SwitchTargets = [.. t.Select(x => i + x)];
                        d.Slots = 1 + slots;
                        break;
                    }
            }
            outp.Add(d);
            i += d.Slots;
        }
        return outp;
    }
}
