using System.Text;
using System.Globalization;

namespace IFixPatch.Core;

/// <summary>把一个方法的 Instr[] 渲染成规范、可读、可直接回编的语义化 IL 文本。</summary>
public sealed class Disassembler(PatchFile p, OpCodeMap map)
{
    private readonly PatchFile _p = p;
    private readonly OpCodeMap _map = map;
    private static readonly HashSet<string> CallFamily = ["Call", "Callvirt", "CallExtern", "Newobj", "Callvirtvirt"];
    private static readonly HashSet<string> TypeOperand =
        [ "Ldtype", "Ldtoken", "Box", "Unbox", "Unbox_Any", "Castclass", "Isinst", "Newarr",
          "Initobj", "Ldobj", "Stobj", "Cpobj", "Constrained", "Sizeof", "Mkrefany",
          "Refanyval", "Ldelem_Any", "Stelem_Any", "Ldelema" ];
    private static readonly HashSet<string> FieldFamily = ["Ldfld", "Stfld", "Ldflda", "Ldsfld", "Stsfld", "Ldsflda"];
    // 相对偏移分支（target = i + operand）。Leave 单独处理（绝对目标）。
    private static readonly HashSet<string> RelBranch =
        [ "Br", "Brfalse", "Brtrue", "Beq", "Bge", "Bgt", "Ble", "Blt",
          "Bne_Un", "Bge_Un", "Bgt_Un", "Ble_Un", "Blt_Un" ];

    private sealed class Line
    {
        public int Index;
        public string Mnemonic = "";
        public int Operand;
        public string? OperandText;
        public int Consumed = 1;
        public string Annot = "";
    }

    /// <summary>
    /// 统计每条字符串常量被 <c>Ldstr</c> 引用的次数。必须走与反汇编相同的解码流程：
    /// <c>Ldc_I8</c>/<c>Ldc_R8</c>/<c>Switch</c> 会借用后续槽位存放立即数，
    /// 直接线性扫描 <c>Instr[]</c> 会把借位槽当成指令，误报出不存在的引用。
    /// </summary>
    public int[] CountStringUses()
    {
        var uses = new int[_p.InternStrings.Count];
        var discard = new HashSet<int>();
        foreach (var m in _p.Methods)
        {
            if (m.IsEmpty) continue;
            int i = 0;
            while (i < m.Code.Count)
            {
                var line = Decode(m.Code, i, discard);
                if (line.Mnemonic == "Ldstr" && line.Operand >= 0 && line.Operand < uses.Length)
                    uses[line.Operand]++;
                i += line.Consumed;
            }
        }
        return uses;
    }

    public string Format(IFixMethod m)
    {
        var lines = new List<Line>();
        var labels = new HashSet<int>();

        // pass 1：解码 + 收集跳转目标 / 异常区边界作为标签
        int i = 0;
        while (i < m.Code.Count)
        {
            var line = Decode(m.Code, i, labels);
            lines.Add(line);
            i += line.Consumed;
        }
        foreach (var eh in m.Handlers)
        {
            labels.Add(eh.TryStart); labels.Add(eh.TryEnd);
            labels.Add(eh.HandlerStart); labels.Add(eh.HandlerEnd);
            if (eh.HandlerEnd == -1) labels.Remove(-1);
            if (eh.TryEnd == -1) labels.Remove(-1);
            if (eh.HandlerStart == -1) labels.Remove(-1);
            if (eh.TryStart == -1) labels.Remove(-1);
        }

        // pass 2：渲染（无陈旧 PC 行号前缀，仅在跳转/EH 目标位置放标签）
        var sb = new StringBuilder();
        foreach (var eh in m.Handlers)
        {
            static string fmt(int v) => v == -1 ? "-1" : $"L{v:0000}";
            sb.Append($"    .eh {HandlerKind(eh)} try[{fmt(eh.TryStart)}..{fmt(eh.TryEnd)}) " +
                      $"handler[{fmt(eh.HandlerStart)}..{fmt(eh.HandlerEnd)})" +
                      $"{(eh.HandlerType == 0 ? $" catch {(eh.CatchTypeId < 0 ? "object" : ($"type#{eh.CatchTypeId}"))}" : "")}\n");
        }

        foreach (var line in lines)
        {
            if (labels.Contains(line.Index)) sb.Append($"  L{line.Index:0000}:\n");
            var operand = line.OperandText ?? line.Operand.ToString(CultureInfo.InvariantCulture);
            sb.Append($"    {line.Mnemonic,-14} {operand}");
            if (line.Annot.Length > 0) sb.Append($"   ; {line.Annot}");
            sb.Append('\n');
        }
        if (labels.Contains(m.Code.Count)) sb.Append($"  L{m.Code.Count:0000}:\n");
        return sb.ToString();
    }

    /// <summary>解码 code[i]，填充跳转目标到 labels，返回渲染信息（含借用槽数）。</summary>
    private Line Decode(List<Instr> code, int i, HashSet<int> labels)
    {
        var ins = code[i];
        bool named = _map.TryName(ins.Code, out var mn);
        mn ??= $"code#{ins.Code}";
        var line = new Line { Index = i, Mnemonic = mn, Operand = ins.Operand };

        if (!named)
        {
            // 无映射：无法判断是否借用后续槽，逐槽线性打印。
        }
        else if (mn == "StackSpace")
        {
            int locals = (int)((uint)ins.Operand >> 16);
            int maxStack = ins.Operand & 0xFFFF;
            line.OperandText = $"locals={locals} maxStack={maxStack}";
        }
        else if (mn == "Ldc_I8" || mn == "Ldc_R8")
        {
            if (i + 1 < code.Count)
            {
                var slot = code[i + 1];
                long bits = (uint)slot.Code | ((long)slot.Operand << 32);
                string primary;
                if (mn == "Ldc_I8")
                {
                    primary = bits.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    var d = BitConverter.Int64BitsToDouble(bits);
                    var g17 = d.ToString("G17", CultureInfo.InvariantCulture);
                    primary = !double.IsNaN(d) && !double.IsInfinity(d) &&
                              double.TryParse(g17, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                              BitConverter.DoubleToInt64Bits(parsed) == bits
                        ? g17
                        : $"bits64:0x{unchecked((ulong)bits):X16}";
                }
                if (ins.Operand != 0)
                    primary += $" raw=0x{unchecked((uint)ins.Operand):X8}";
                line.OperandText = primary;
                line.Annot = $"0x{unchecked((ulong)bits):X16}";
                line.Consumed = 2;
            }
        }
        else if (mn == "Ldc_R4")
        {
            var f = BitConverter.Int32BitsToSingle(ins.Operand);
            var g9 = f.ToString("G9", CultureInfo.InvariantCulture);
            line.OperandText = !float.IsNaN(f) && !float.IsInfinity(f) &&
                               float.TryParse(g9, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                               BitConverter.SingleToInt32Bits(parsed) == ins.Operand
                ? g9 + "f"
                : $"bits32:0x{unchecked((uint)ins.Operand):X8}";
        }
        else if (mn == "Ldstr")
        {
            line.OperandText = $"str#{ins.Operand}";
            if (ins.Operand >= 0 && ins.Operand < _p.InternStrings.Count)
                line.Annot = $"\"{Escape(_p.InternStrings[ins.Operand])}\"";
        }
        else if (mn == "Switch")
        {
            int n = ins.Operand;
            long borrowedSlots = ((long)n + 1) / 2;
            if (n < 0 || borrowedSlots > code.Count - i - 1)
                throw new InvalidDataException($"Invalid or truncated Switch at instruction {i}: {n} cases.");
            int slots = (int)borrowedSlots;
            var targets = new List<int>();
            for (int s = 0; s < slots; s++)
            {
                var slot = code[i + 1 + s];
                targets.Add(slot.Code);
                if (targets.Count < n) targets.Add(slot.Operand);
            }
            var abs = targets.Select(t => i + t).ToList();
            foreach (var t in abs)
                if (t >= 0) labels.Add(t);
            var targetList = string.Join(", ", abs.Select(t => t >= 0 ? $"L{t:0000}" : t.ToString(CultureInfo.InvariantCulture)));
            var operandText = $"[{targetList}]";
            if (n % 2 != 0 && code[i + slots].Operand != 0)
                operandText += $" pad=0x{unchecked((uint)code[i + slots].Operand):X8}";
            line.OperandText = operandText;
            line.Annot = $"{n} cases";
            line.Consumed = 1 + slots;
        }
        else if (CallFamily.Contains(mn))
        {
            int id = ins.Operand & 0xFFFF, pc = (int)((uint)ins.Operand >> 16);
            switch (mn)
            {
                case "CallExtern":
                case "Newobj":
                    line.OperandText = $"extern#{id} argc={pc}";
                    line.Annot = FormatExtern(id);
                    break;
                case "Callvirtvirt":
                    line.OperandText = $"vtable[{id}] argc={pc}";
                    break;
                default:
                    line.OperandText = $"method#{id} argc={pc}";
                    break;
            }
        }
        else if (TypeOperand.Contains(mn))
        {
            line.OperandText = $"type#{ins.Operand}";
            if (ins.Operand >= 0)
                line.Annot = PrettyType(ins.Operand);
        }
        else if (FieldFamily.Contains(mn))
        {
            if (ins.Operand >= 0)
            {
                line.OperandText = $"field#{ins.Operand}";
                if (ins.Operand < _p.Fields.Count)
                {
                    var f = _p.Fields[ins.Operand];
                    line.Annot = $"{PrettyType(f.DeclaringTypeId)}.{f.Name}{(f.IsNew ? " (new)" : "")}";
                }
            }
            else
            {
                // 负数操作数分两种语义：实例形式寻址栈上闭包实例的字段（下标各闭包自算），
                // 静态形式才是全局唯一的 VM 静态字段表。
                int neg = unchecked(-(ins.Operand + 1));
                line.OperandText = mn is "Ldfld" or "Stfld" or "Ldflda"
                    ? $"storeyField[{neg}]"
                    : $"vmStaticField[{neg}]";
            }
        }
        else if (mn == "Newanon")
        {
            line.OperandText = $"anonStorey#{ins.Operand}";
        }
        else if (mn == "Leave")
        {
            if (ins.Operand >= 0)
            {
                labels.Add(ins.Operand);
                line.OperandText = $"L{ins.Operand:0000}";
            }
            line.Annot = "abs";
        }
        else if (RelBranch.Contains(mn))
        {
            int target = i + ins.Operand;
            if (target >= 0)
            {
                labels.Add(target);
                line.OperandText = $"L{target:0000}";
            }
        }
        return line;
    }

    private static string HandlerKind(Eh eh) => eh.HandlerType switch
    {
        0 => "catch",
        1 => "filter",
        2 => "finally",
        4 => "fault",
        _ => $"type{eh.HandlerType}"
    };

    public string FormatExtern(int id) =>
        id < 0 || id >= _p.ExternMethods.Count ? $"<externMethod#{id}>" : FormatSig(_p.ExternMethods[id]);

    public string FormatSig(ExternMethodSig sig)
    {
        var ps = new List<string>();
        foreach (var pr in sig.Params)
            ps.Add(pr.IsGeneric ? (pr.GenericName ?? "T") : PrettyType(pr.TypeId));

        string generic = sig.IsGenericInstance && sig.GenericArgTypeIds.Count > 0
            ? "<" + string.Join(", ", sig.GenericArgTypeIds.Select(PrettyType)) + ">"
            : "";

        return $"{PrettyType(sig.DeclaringTypeId)}::{sig.Name}{generic}({string.Join(", ", ps)})";
    }

    /// <summary>取外部类型的可读全名：裁掉 AQN 的程序集后缀（按括号深度找顶层第一个逗号）。</summary>
    private string PrettyType(int id) => Pretty(_p.TypeName(id));

    private static string Pretty(string aqn)
    {
        int depth = 0;
        for (int i = 0; i < aqn.Length; i++)
        {
            char c = aqn[i];
            if (c == '[') depth++;
            else if (c == ']') depth--;
            else if (c == ',' && depth == 0) return aqn[..i];
        }
        return aqn;
    }

    public static string Escape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");

    public static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\') { sb.Append(s[i]); continue; }
            if (i + 1 >= s.Length) throw new InvalidDataException("Unterminated escape sequence in string literal.");
            sb.Append(s[++i] switch
            {
                '\\' => '\\',
                '"' => '"',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                var other => throw new InvalidDataException($"Unsupported escape sequence \\{other} in string literal."),
            });
        }
        return sb.ToString();
    }
}
