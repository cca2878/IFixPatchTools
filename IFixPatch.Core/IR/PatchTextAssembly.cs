using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IFixPatch.Core.IR;

public sealed class DisassembleOptions
{
    public IReadOnlyCollection<int>? MethodIds { get; set; }
    public IReadOnlyCollection<string>? MethodPatterns { get; set; }
}

/// <summary>
/// Canonical patch IL overlay text format: editable method bodies and optional intern string table.
/// Structural side tables (.meta, extern types/methods, fields, storeys) remain owned by the base patch
/// (inspect via <c>patch info</c> or edit structurally via <c>.ir.json</c>).
/// </summary>
public static class PatchTextAssembly
{
    private static readonly HashSet<string> CallMethodOps = ["Call", "Callvirt"];
    private static readonly HashSet<string> CallExternOps = ["CallExtern", "Newobj"];
    private static readonly HashSet<string> InstanceFieldOps = ["Ldfld", "Stfld", "Ldflda"];
    private static readonly HashSet<string> StaticFieldOps = ["Ldsfld", "Stsfld", "Ldsflda"];
    private static readonly HashSet<string> TypeOps =
        [ "Ldtype", "Ldtoken", "Box", "Unbox", "Unbox_Any", "Castclass", "Isinst", "Newarr",
          "Initobj", "Ldobj", "Stobj", "Cpobj", "Constrained", "Sizeof", "Mkrefany",
          "Refanyval", "Ldelem_Any", "Stelem_Any", "Ldelema" ];
    private static readonly HashSet<string> Branches =
        ["Br", "Brtrue", "Brfalse", "Beq", "Bge", "Bgt", "Ble", "Blt", "Bne_Un", "Bge_Un", "Bgt_Un", "Ble_Un", "Blt_Un"];

    public static string Disassemble(PatchFile patch, OpCodeMap map) => Disassemble(patch, map, null);

    public static string Disassemble(PatchFile patch, OpCodeMap map, DisassembleOptions? options)
    {
        options ??= new DisassembleOptions();
        var text = new StringBuilder();
        var disassembler = new Disassembler(patch, map);
        var fixByMethodId = patch.FixList
            .GroupBy(f => f.MethodId)
            .ToDictionary(g => g.Key, g => g.Select(x => disassembler.FormatSig(x.Method)).ToList());

        var isFiltered = options.MethodIds is { Count: > 0 } || options.MethodPatterns is { Count: > 0 };
        var selectedMethods = SelectMethods(patch, fixByMethodId, options);

        if (!isFiltered && patch.InternStrings.Count > 0)
        {
            text.AppendLine($".intern_strings {patch.InternStrings.Count}");
            for (var i = 0; i < patch.InternStrings.Count; i++)
                text.AppendLine($"  #{i} \"{Escape(patch.InternStrings[i])}\"");
        }

        foreach (var method in selectedMethods)
        {
            if (fixByMethodId.TryGetValue(method.Id, out var fixSigs))
                foreach (var sig in fixSigs)
                    text.AppendLine($"; fix: {sig}");
            text.AppendLine($".method #{method.Id}");
            text.Append(disassembler.Format(method));
        }
        return text.ToString();
    }

    private static List<IFixMethod> SelectMethods(
        PatchFile patch,
        Dictionary<int, List<string>> fixByMethodId,
        DisassembleOptions options)
    {
        var nonEmpty = patch.Methods.Where(method => !method.IsEmpty).ToList();
        var hasIds = options.MethodIds is { Count: > 0 };
        var hasPatterns = options.MethodPatterns is { Count: > 0 };
        if (!hasIds && !hasPatterns)
            return nonEmpty;

        var idSet = new HashSet<int>(options.MethodIds ?? []);
        var patterns = new List<string>();
        if (options.MethodPatterns is not null)
        {
            foreach (var raw in options.MethodPatterns)
            {
                var trimmed = raw.Trim();
                if (trimmed.Length == 0) continue;
                var idCandidate = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
                if (int.TryParse(idCandidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
                    idSet.Add(parsedId);
                else
                    patterns.Add(trimmed);
            }
        }

        var matched = nonEmpty.Where(m =>
            idSet.Contains(m.Id) ||
            (patterns.Count > 0 &&
             fixByMethodId.TryGetValue(m.Id, out var sigs) &&
             sigs.Any(sig => patterns.Any(p => sig.Contains(p, StringComparison.OrdinalIgnoreCase)))))
            .ToList();

        if (matched.Count == 0)
            throw new InvalidDataException("No non-empty patch methods matched the requested --method filter.");
        return matched;
    }

    public static PatchFile Assemble(string text, PatchFile basePatch, OpCodeMap map) => Assemble(text, basePatch, map, out _);

    public static PatchFile Assemble(string text, PatchFile basePatch, OpCodeMap map, out OpCodeMap effectiveMap)
    {
        if (!basePatch.FullyParsed || basePatch.TrailingBytes != 0)
            throw new InvalidDataException("The base patch must be fully parsed with no trailing bytes.");

        var validation = map.Validate();
        if (validation.Unknown.Count != 0 || validation.ValueConflicts.Count != 0 || validation.NameConflicts.Count != 0)
            throw new InvalidDataException("Invalid opcode map.");
        effectiveMap = map;
        var pairs = map.Enumerate().ToDictionary(item => item.Value, item => item.Key, StringComparer.Ordinal);

        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0 && !line.StartsWith(';')).ToArray();
        foreach (var line in lines.Where(line => line.StartsWith('.')))
        {
            if (line.StartsWith(".meta ", StringComparison.Ordinal) ||
                line.StartsWith(".opcode_map ", StringComparison.Ordinal) ||
                line.StartsWith(".extern_types ", StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Directive '{line.Split(' ')[0]}' is not part of the canonical .il overlay format. " +
                    "Supply opcode mapping via --target/--opcode-map/--dump, or edit side tables in .ir.json.");
            if (!line.StartsWith(".intern_strings ", StringComparison.Ordinal) &&
                !line.StartsWith(".method ", StringComparison.Ordinal) &&
                !line.StartsWith(".eh ", StringComparison.Ordinal))
                throw new InvalidDataException("Unknown directive: " + line);
        }

        if (lines.Count(line => line.StartsWith(".intern_strings ", StringComparison.Ordinal)) > 1)
            throw new InvalidDataException("Duplicate section: .intern_strings");

        var document = PatchDocument.FromPatchFile(basePatch, map);
        var result = document.ToPatchFile(out _);

        int at = 0;
        if (at < lines.Length && lines[at].StartsWith(".intern_strings ", StringComparison.Ordinal))
        {
            var end = at + 1;
            while (end < lines.Length && !lines[end].StartsWith('.')) end++;
            var editedStrings = ParseInternStrings(lines[at..end]);
            result.InternStrings.Clear();
            result.InternStrings.AddRange(editedStrings);
            at = end;
        }

        if (at < lines.Length && !lines[at].StartsWith(".method ", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected text outside a method: " + lines[at]);

        var seen = new HashSet<int>();
        for (; at < lines.Length; at++)
        {
            if (!lines[at].StartsWith(".method", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected text outside a method: " + lines[at]);
            var header = Regex.Match(lines[at], @"^\.method\s+#(\d+)(?:\s+code\s+\d+\s+eh\s+\d+)?$");
            if (!header.Success) throw new InvalidDataException("Malformed method header: " + lines[at]);
            var id = Integer(header.Groups[1].Value);
            if (id >= result.Methods.Count || !seen.Add(id))
                throw new InvalidDataException($"Unknown or duplicate method#{id}.");
            var end = at + 1;
            while (end < lines.Length && !lines[end].StartsWith(".method", StringComparison.Ordinal)) end++;
            result.Methods[id] = ParseMethod(id, lines[(at + 1)..end], pairs, result);
            at = end - 1;
        }

        PatchValidation.RequireValid(result, effectiveMap);
        return result;
    }

    private static List<string> ParseInternStrings(string[] section)
    {
        var count = Integer(section[0][".intern_strings ".Length..]);
        if (count < 0 || section.Length != count + 1)
            throw new InvalidDataException($"Invalid .intern_strings count: declared {count}, found {section.Length - 1} entries.");
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var match = Regex.Match(section[i + 1], @"^#(\d+)\s+""((?:[^""\\]|\\.)*)""$");
            if (!match.Success)
                throw new InvalidDataException("Malformed .intern_strings entry: " + section[i + 1]);
            var index = Integer(match.Groups[1].Value);
            if (index != i)
                throw new InvalidDataException($".intern_strings indices must be sequential starting at #0; expected #{i}, found #{index}.");
            result.Add(Disassembler.Unescape(match.Groups[2].Value));
        }
        return result;
    }

    private sealed record Logical(string Name, string Operand, string Comment);

    private static IFixMethod ParseMethod(int id, string[] lines, Dictionary<string, int> codes, PatchFile patch)
    {
        var logical = new List<Logical>();
        var labels = new Dictionary<string, int>(StringComparer.Ordinal);
        var handlers = new List<string>();
        foreach (var line in lines)
        {
            if (line.StartsWith(".eh ", StringComparison.Ordinal)) { handlers.Add(line); continue; }
            var label = Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*):$");
            if (label.Success)
            {
                if (!labels.TryAdd(label.Groups[1].Value, logical.Count))
                    throw new InvalidDataException("Duplicate label: " + line);
                continue;
            }
            var (codePart, commentPart) = SplitComment(line);
            var match = Regex.Match(codePart, @"^(?:\d+\s+)?(code#-?\d+|\w+)(?:\s+(.*))?$");
            if (!match.Success) throw new InvalidDataException("Malformed instruction: " + line);
            logical.Add(new Logical(match.Groups[1].Value, match.Groups[2].Value.Trim(), commentPart));
        }

        var raw = new List<Instr>();
        var positions = new List<int>();
        var switchTargetsByLogical = new Dictionary<int, (string[] Targets, int? Padding)>();

        foreach (var (instruction, logicalIndex) in logical.Select((ins, idx) => (ins, idx)))
        {
            positions.Add(raw.Count);
            if (!codes.TryGetValue(instruction.Name, out var code))
            {
                if (!instruction.Name.StartsWith("code#", StringComparison.Ordinal) || !int.TryParse(instruction.Name[5..], out code))
                    throw new InvalidDataException(
                        codes.Count == 0
                            ? $"Unknown instruction '{instruction.Name}' (no opcode map was supplied; pass --target, --opcode-map, or --dump)."
                            : "Unknown instruction: " + instruction.Name);
            }

            if (instruction.Name is "Ldc_I8" or "Ldc_R8")
            {
                var (primaryOperand, bits) = ParseWideConstant(instruction);
                raw.Add(new Instr { Code = code, Operand = primaryOperand });
                raw.Add(new Instr { Code = (int)bits, Operand = (int)(bits >> 32) });
            }
            else if (instruction.Name == "Ldc_R4")
            {
                raw.Add(new Instr { Code = code, Operand = ParseFloat32Operand(instruction.Operand) });
            }
            else if (instruction.Name == "Switch")
            {
                var (targets, padding) = ParseSwitchOperand(instruction);
                if (targets.Length > 2_000_000) throw new InvalidDataException("Invalid Switch count.");
                switchTargetsByLogical[logicalIndex] = (targets, padding);
                raw.Add(new Instr { Code = code, Operand = targets.Length });
                for (var slot = 0; slot < (targets.Length + 1) / 2; slot++) raw.Add(new Instr());
            }
            else if (instruction.Name == "StackSpace")
            {
                raw.Add(new Instr { Code = code, Operand = ParseStackSpaceOperand(instruction.Operand) });
            }
            else if (CallMethodOps.Contains(instruction.Name))
            {
                raw.Add(new Instr { Code = code, Operand = ParsePackedCallOperand(instruction.Operand, "method#", isBracketed: false) });
            }
            else if (CallExternOps.Contains(instruction.Name))
            {
                raw.Add(new Instr { Code = code, Operand = ParsePackedCallOperand(instruction.Operand, "extern#", isBracketed: false) });
            }
            else if (instruction.Name == "Callvirtvirt")
            {
                raw.Add(new Instr { Code = code, Operand = ParsePackedCallOperand(instruction.Operand, "vtable", isBracketed: true) });
            }
            else if (InstanceFieldOps.Contains(instruction.Name))
            {
                raw.Add(new Instr { Code = code, Operand = ParseFieldOperand(instruction.Operand, "storeyField") });
            }
            else if (StaticFieldOps.Contains(instruction.Name))
            {
                raw.Add(new Instr { Code = code, Operand = ParseFieldOperand(instruction.Operand, "vmStaticField") });
            }
            else if (instruction.Name == "Ldstr")
            {
                raw.Add(new Instr { Code = code, Operand = ParseLdstrOperand(instruction.Operand, patch.InternStrings) });
            }
            else if (TypeOps.Contains(instruction.Name))
            {
                raw.Add(new Instr { Code = code, Operand = ParsePrefixedIndex(instruction.Operand, "type#") });
            }
            else if (instruction.Name == "Newanon")
            {
                raw.Add(new Instr { Code = code, Operand = ParsePrefixedIndex(instruction.Operand, "anonStorey#") });
            }
            else if (Branches.Contains(instruction.Name) || instruction.Name == "Leave")
            {
                var operand = IsLabelToken(instruction.Operand) ? 0 : instruction.Operand.Length == 0 ? 0 : Integer(instruction.Operand);
                raw.Add(new Instr { Code = code, Operand = operand });
            }
            else
            {
                var operand = instruction.Operand.Length == 0 ? 0 : Integer(instruction.Operand);
                raw.Add(new Instr { Code = code, Operand = operand });
            }
        }
        positions.Add(raw.Count);

        int Bound(string value, bool end = false)
        {
            if (IsLabelToken(value))
            {
                if (!labels.TryGetValue(value, out var index)) throw new InvalidDataException("Undefined label: " + value);
                return positions[index];
            }
            if (end && value == "-1") return -1;
            return Integer(value);
        }

        for (var i = 0; i < logical.Count; i++)
        {
            var instruction = logical[i]; var position = positions[i];
            if (Branches.Contains(instruction.Name) || instruction.Name == "Leave")
            {
                string? target = null;
                if (IsLabelToken(instruction.Operand))
                    target = instruction.Operand;
                else
                {
                    var annotated = Regex.Match(instruction.Comment, @"(?:->|→)\s*([A-Za-z_][A-Za-z0-9_]*)");
                    if (annotated.Success) target = annotated.Groups[1].Value;
                }
                if (target is not null)
                {
                    var absolute = Bound(target);
                    raw[position] = new Instr { Code = raw[position].Code, Operand = instruction.Name == "Leave" ? absolute : absolute - position };
                }
            }
            else if (instruction.Name == "Switch")
            {
                var (targets, padding) = switchTargetsByLogical[i];
                var count = targets.Length;
                for (var n = 0; n < count; n++)
                {
                    var index = position + 1 + n / 2; var slot = raw[index];
                    if (n % 2 == 0) slot.Code = Bound(targets[n]) - position; else slot.Operand = Bound(targets[n]) - position;
                    raw[index] = slot;
                }
                if (count % 2 != 0 && padding is { } padValue)
                {
                    var index = position + (count + 1) / 2; var slot = raw[index];
                    slot.Operand = padValue; raw[index] = slot;
                }
            }
        }

        var method = new IFixMethod { Id = id, Code = raw };
        foreach (var line in handlers)
        {
            var match = Regex.Match(line, @"^\.eh\s+(catch|filter|finally|fault)\s+try\[([^.]*)\.\.([^)]*)\)\s+handler\[([^.]*)\.\.([^)]*)\)(?:\s+catch\s+(.+))?$");
            if (!match.Success) throw new InvalidDataException("Malformed exception region: " + line);
            var catchType = -1;
            if (match.Groups[6].Success && match.Groups[6].Value != "object")
            {
                var type = match.Groups[6].Value;
                if (type.StartsWith("type#", StringComparison.Ordinal)) catchType = Integer(type[5..]);
                else
                {
                    var matches = patch.ExternTypes.Select((aqn, index) => (aqn, index)).Where(item => item.aqn == type || AqnName(item.aqn) == type).ToArray();
                    if (matches.Length != 1) throw new InvalidDataException("Unknown or ambiguous catch type: " + type);
                    catchType = matches[0].index;
                }
            }
            method.Handlers.Add(new Eh
            {
                HandlerType = match.Groups[1].Value switch { "catch" => 0, "filter" => 1, "finally" => 2, "fault" => 4, _ => throw new InvalidDataException() },
                CatchTypeId = catchType, TryStart = Bound(match.Groups[2].Value), TryEnd = Bound(match.Groups[3].Value, true),
                HandlerStart = Bound(match.Groups[4].Value), HandlerEnd = Bound(match.Groups[5].Value, true),
            });
        }
        return method;
    }

    private static (string Code, string Comment) SplitComment(string line)
    {
        var inString = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == ';')
                return (line[..i].Trim(), line[(i + 1)..].Trim());
        }
        return (line.Trim(), "");
    }

    private static bool IsLabelToken(string token) =>
        token.Length > 0 && (char.IsLetter(token[0]) || token[0] == '_') &&
        !token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
        token.All(c => char.IsLetterOrDigit(c) || c == '_');

    private static int ParseStackSpaceOperand(string operand)
    {
        if (operand.Length == 0) return 0;
        var match = Regex.Match(operand, @"^locals=(\d+)\s+maxStack=(\d+)$");
        if (match.Success)
        {
            var locals = uint.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var maxStack = uint.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (locals > 0xFFFF || maxStack > 0xFFFF)
                throw new InvalidDataException($"StackSpace values out of 16-bit range: {operand}");
            return unchecked((int)((locals << 16) | maxStack));
        }
        return Integer(operand);
    }

    private static int ParsePackedCallOperand(string operand, string targetKind, bool isBracketed)
    {
        if (operand.Length == 0) return 0;
        var pattern = isBracketed
            ? $@"^{Regex.Escape(targetKind)}\[(\d+)\]\s+argc=(\d+)$"
            : $@"^{Regex.Escape(targetKind)}(\d+)\s+argc=(\d+)$";
        var match = Regex.Match(operand, pattern);
        if (match.Success)
        {
            var id = uint.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var argc = uint.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (id > 0xFFFF || argc > 0xFFFF)
                throw new InvalidDataException($"Packed call operand out of 16-bit range: {operand}");
            return unchecked((int)((argc << 16) | id));
        }
        return Integer(operand);
    }

    private static int ParseFieldOperand(string operand, string negativeKind)
    {
        if (operand.Length == 0) return 0;
        if (operand.StartsWith("field#", StringComparison.Ordinal))
        {
            var id = Integer(operand[6..]);
            if (id < 0) throw new InvalidDataException($"Negative field# index is invalid: {operand}");
            return id;
        }
        var negMatch = Regex.Match(operand, $@"^{Regex.Escape(negativeKind)}\[(\d+)\]$");
        if (negMatch.Success)
        {
            var index = uint.Parse(negMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            if (index > int.MaxValue)
                throw new InvalidDataException($"{negativeKind} index out of range: {operand}");
            return unchecked(-((int)index + 1));
        }
        return Integer(operand);
    }

    private static int ParseLdstrOperand(string operand, List<string> internStrings)
    {
        if (operand.Length == 0) return 0;
        if (operand.StartsWith("str#", StringComparison.Ordinal))
            return Integer(operand[4..]);
        if (operand.StartsWith('"'))
        {
            var match = Regex.Match(operand, @"^""((?:[^""\\]|\\.)*)""$");
            if (!match.Success)
                throw new InvalidDataException("Malformed string literal operand: " + operand);
            var value = Disassembler.Unescape(match.Groups[1].Value);
            var existing = internStrings.IndexOf(value);
            if (existing >= 0) return existing;
            internStrings.Add(value);
            return internStrings.Count - 1;
        }
        return Integer(operand);
    }

    private static int ParsePrefixedIndex(string operand, string prefix)
    {
        if (operand.Length == 0) return 0;
        if (operand.StartsWith(prefix, StringComparison.Ordinal))
            return Integer(operand[prefix.Length..]);
        return Integer(operand);
    }

    private static (int PrimaryOperand, long Bits) ParseWideConstant(Logical instruction)
    {
        var opText = instruction.Operand;
        if (string.IsNullOrWhiteSpace(opText))
            throw new InvalidDataException($"{instruction.Name} requires an operand value.");

        // Backward-compatible comment form: `Ldc_I8 0 ; bits64=0x...` or `Ldc_I8 0 ; = -123`
        var legacyBits = Regex.Match(instruction.Comment, @"bits64=0x([0-9a-fA-F]{16})\b");
        if (legacyBits.Success)
        {
            var bits = unchecked((long)ulong.Parse(legacyBits.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return (Integer(opText), bits);
        }
        var legacyVal = Regex.Match(instruction.Comment, @"^=\s*(\S+)");
        if (legacyVal.Success)
        {
            var bits = instruction.Name == "Ldc_I8"
                ? long.Parse(legacyVal.Groups[1].Value, CultureInfo.InvariantCulture)
                : BitConverter.DoubleToInt64Bits(double.Parse(legacyVal.Groups[1].Value, CultureInfo.InvariantCulture));
            return (Integer(opText), bits);
        }

        // First-class operand form: `<value>` or `bits64:0x<16hex>`, optionally followed by `raw=0x<8hex>`
        int primary = 0;
        var rawMatch = Regex.Match(opText, @"\s+raw=0x([0-9a-fA-F]{8})$");
        if (rawMatch.Success)
        {
            primary = unchecked((int)uint.Parse(rawMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            opText = opText[..rawMatch.Index].Trim();
        }

        var bitsMatch = Regex.Match(opText, @"^bits64:0x([0-9a-fA-F]{16})$");
        if (bitsMatch.Success)
            return (primary, unchecked((long)ulong.Parse(bitsMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));

        if (instruction.Name == "Ldc_I8")
        {
            var value = opText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? unchecked((long)ulong.Parse(opText[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                : long.Parse(opText, CultureInfo.InvariantCulture);
            return (primary, value);
        }
        else
        {
            var value = double.Parse(opText, CultureInfo.InvariantCulture);
            return (primary, BitConverter.DoubleToInt64Bits(value));
        }
    }

    private static int ParseFloat32Operand(string operand)
    {
        if (operand.Length == 0) return 0;
        var bitsMatch = Regex.Match(operand, @"^bits32:0x([0-9a-fA-F]{8})$");
        if (bitsMatch.Success)
            return unchecked((int)uint.Parse(bitsMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        if ((operand.EndsWith('f') || operand.EndsWith('F')) && !operand.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return BitConverter.SingleToInt32Bits(float.Parse(operand[..^1], CultureInfo.InvariantCulture));
        return Integer(operand);
    }

    private static (string[] Targets, int? Padding) ParseSwitchOperand(Logical instruction)
    {
        var opText = instruction.Operand;
        if (opText.StartsWith('['))
        {
            // First-class syntax: `[L0010, L0020]` optionally followed by `pad=0x12345678`
            var m = Regex.Match(opText, @"^\[([^\]]*)\](?:\s+pad=0x([0-9a-fA-F]{8}))?$");
            if (!m.Success)
                throw new InvalidDataException("Malformed Switch target list: " + opText);
            var targets = m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            int? pad = m.Groups[2].Success
                ? unchecked((int)uint.Parse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                : null;
            return (targets, pad);
        }

        // Legacy syntax: `Switch <count> ; -> [L0010, L0020] padding=0x...`
        var count = opText.Length == 0 ? 0 : Integer(opText);
        if (count < 0 || count > 2_000_000) throw new InvalidDataException("Invalid Switch count.");
        if (count == 0) return ([], null);
        var commentMatch = Regex.Match(instruction.Comment, @"(?:->|→)\s*\[([^\]]*)\]");
        var legacyTargets = commentMatch.Success
            ? commentMatch.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];
        if (legacyTargets.Length != count)
            throw new InvalidDataException("Switch target count does not match its operand.");
        var padMatch = Regex.Match(instruction.Comment, @"padding=0x([0-9a-fA-F]{8})\b");
        int? legacyPad = padMatch.Success
            ? unchecked((int)uint.Parse(padMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
            : null;
        return (legacyTargets, legacyPad);
    }

    private static int Integer(string value) => value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? unchecked((int)uint.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : int.Parse(value, CultureInfo.InvariantCulture);
    private static string AqnName(string value) { var depth = 0; for (var i = 0; i < value.Length; i++) { if (value[i] == '[') depth++; if (value[i] == ']') depth--; if (value[i] == ',' && depth == 0) return value[..i]; } return value; }
    private static string Escape(string value) => Disassembler.Escape(value);
}
