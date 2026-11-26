using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IFixPatch.Core.IR;

public sealed class DisassembleOptions
{
    public IReadOnlyCollection<int>? MethodIds { get; set; }
    public IReadOnlyCollection<string>? MethodPatterns { get; set; }
    public bool IncludeHeader { get; set; } = true;
}

/// <summary>Editable method bodies and intern string table. Structural side tables remain owned by the base patch.</summary>
public static class PatchTextAssembly
{
    public static string Disassemble(PatchFile patch, OpCodeMap map) => Disassemble(patch, map, null);

    public static string Disassemble(PatchFile patch, OpCodeMap map, DisassembleOptions? options)
    {
        options ??= new DisassembleOptions();
        var text = new StringBuilder();
        var disassembler = new Disassembler(patch, map);
        var fixByMethodId = patch.FixList
            .GroupBy(f => f.MethodId)
            .ToDictionary(g => g.Key, g => g.Select(x => disassembler.FormatSig(x.Method)).ToList());

        var selectedMethods = SelectMethods(patch, fixByMethodId, options);
        if (options.IncludeHeader)
            AppendHeader(text, patch, map);

        foreach (var method in selectedMethods)
        {
            if (fixByMethodId.TryGetValue(method.Id, out var fixSigs))
                foreach (var sig in fixSigs)
                    text.AppendLine($"; fix: {sig}");
            text.AppendLine($".method #{method.Id} code {method.Code.Count} eh {method.Handlers.Count}");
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

    private static void AppendHeader(StringBuilder text, PatchFile patch, OpCodeMap map)
    {
        text.AppendLine($".meta magic 0x{patch.Magic:X16} bridge \"{Escape(patch.InterfaceBridgeType)}\" wrapper \"{Escape(patch.WrapperManagerType)}\" idmap \"{Escape(patch.IdMapSuffix)}\"");
        text.AppendLine($".opcode_map {map.Count}");
        foreach (var item in map.Enumerate().OrderBy(item => item.Value)) text.AppendLine($"  {item.Value} = {item.Key}");
        text.AppendLine($".extern_types {patch.ExternTypes.Count}");
        for (var i = 0; i < patch.ExternTypes.Count; i++) text.AppendLine($"  #{i} \"{Escape(patch.ExternTypes[i])}\"");
        text.AppendLine($".intern_strings {patch.InternStrings.Count}");
        for (var i = 0; i < patch.InternStrings.Count; i++) text.AppendLine($"  #{i} \"{Escape(patch.InternStrings[i])}\"");
    }

    public static PatchFile Assemble(string text, PatchFile basePatch, OpCodeMap map) => Assemble(text, basePatch, map, out _);

    public static PatchFile Assemble(string text, PatchFile basePatch, OpCodeMap map, out OpCodeMap effectiveMap)
    {
        if (!basePatch.FullyParsed || basePatch.TrailingBytes != 0) throw new InvalidDataException("The base patch must be fully parsed with no trailing bytes.");
        var lines = text.Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0 && !line.StartsWith(';')).ToArray();
        foreach (var line in lines.Where(line => line.StartsWith('.')))
            if (!new[] { ".meta ", ".opcode_map ", ".extern_types ", ".intern_strings ", ".method ", ".eh " }.Any(line.StartsWith))
                throw new InvalidDataException("Unknown directive: " + line);
        foreach (var prefix in new[] { ".meta ", ".opcode_map ", ".extern_types ", ".intern_strings " })
            if (lines.Count(line => line.StartsWith(prefix, StringComparison.Ordinal)) > 1) throw new InvalidDataException("Duplicate section: " + prefix);

        var pairs = map.Enumerate().ToDictionary(item => item.Value, item => item.Key, StringComparer.Ordinal);
        var mapHeader = Array.FindIndex(lines, line => line.StartsWith(".opcode_map ", StringComparison.Ordinal));
        if (mapHeader >= 0)
        {
            pairs.Clear();
            var count = Integer(lines[mapHeader][12..]);
            if (count < 0 || count > lines.Length - mapHeader - 1) throw new InvalidDataException("Invalid opcode map size.");
            for (var i = 0; i < count; i++)
            {
                var match = Regex.Match(lines[mapHeader + i + 1], @"^(?:(\d+)\s*=\s*(\w+)|(\w+)\s*=\s*(\d+))$");
                if (!match.Success) throw new InvalidDataException("Malformed opcode map entry.");
                var name = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
                var code = Integer(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[4].Value);
                if (!pairs.TryAdd(name, code)) throw new InvalidDataException("Duplicate opcode name: " + name);
            }
        }
        effectiveMap = OpCodeMap.FromPairs(pairs.Select(item => (item.Value, item.Key)));
        if (!map.IsEmpty && effectiveMap.Enumerate().Any(item =>
                map.TryName(item.Key, out var name) && name != item.Value ||
                map.Enumerate().Any(original => original.Value == item.Value && original.Key != item.Key)))
            throw new InvalidDataException("Text opcode map conflicts with the supplied target metadata.");
        var validation = effectiveMap.Validate();
        if (validation.Unknown.Count != 0 || validation.ValueConflicts.Count != 0 || validation.NameConflicts.Count != 0)
            throw new InvalidDataException("Invalid opcode map.");

        var headerBuilder = new StringBuilder();
        AppendHeader(headerBuilder, basePatch, effectiveMap);
        var expected = headerBuilder.ToString().Split('\n').Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();

        static string[] ExtractSection(string[] source, string prefix)
        {
            var start = Array.FindIndex(source, line => line.StartsWith(prefix, StringComparison.Ordinal));
            if (start < 0) return [];
            var end = start + 1;
            while (end < source.Length && !source[end].StartsWith('.')) end++;
            return source[start..end];
        }

        // .meta and .extern_types remain read-only; .intern_strings is editable in IL text.
        foreach (var prefix in new[] { ".meta ", ".extern_types " })
        {
            var section = ExtractSection(lines, prefix);
            if (section.Length != 0 && !section.SequenceEqual(ExtractSection(expected, prefix)))
                throw new InvalidDataException($"{prefix.Trim()} is read-only in IL text; edit IR to change side tables.");
        }

        List<string>? editedStrings = null;
        var stringSection = ExtractSection(lines, ".intern_strings ");
        if (stringSection.Length != 0)
            editedStrings = ParseInternStrings(stringSection);

        for (var at = 0; at < lines.Length && !lines[at].StartsWith(".method ", StringComparison.Ordinal); at++)
        {
            if (lines[at].StartsWith(".meta ", StringComparison.Ordinal)) continue;
            var prefix = new[] { ".opcode_map ", ".extern_types ", ".intern_strings " }
                .FirstOrDefault(prefix => lines[at].StartsWith(prefix, StringComparison.Ordinal));
            if (prefix is null) throw new InvalidDataException("Unexpected text outside a method: " + lines[at]);
            var count = Integer(lines[at][prefix.Length..]);
            if (count < 0 || count > lines.Length - at - 1) throw new InvalidDataException("Invalid section size: " + prefix);
            at += count;
        }

        var document = PatchDocument.FromPatchFile(basePatch, map);
        var result = document.ToPatchFile(out _);
        if (editedStrings is not null)
        {
            result.InternStrings.Clear();
            result.InternStrings.AddRange(editedStrings);
        }

        var seen = new HashSet<int>();
        for (var at = 0; at < lines.Length; at++)
        {
            if (!lines[at].StartsWith(".method", StringComparison.Ordinal)) continue;
            var header = Regex.Match(lines[at], @"^\.method\s+#(\d+)(?:\s+code\s+\d+\s+eh\s+\d+)?$");
            if (!header.Success) throw new InvalidDataException("Malformed method header: " + lines[at]);
            var id = Integer(header.Groups[1].Value);
            if (id >= result.Methods.Count || !seen.Add(id)) throw new InvalidDataException($"Unknown or duplicate method#{id}.");
            var end = at + 1;
            while (end < lines.Length && !lines[end].StartsWith(".method", StringComparison.Ordinal)) end++;
            result.Methods[id] = ParseMethod(id, lines[(at + 1)..end], pairs, basePatch);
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
            var label = Regex.Match(line, @"^(L\d+):$");
            if (label.Success)
            {
                if (!labels.TryAdd(label.Groups[1].Value, logical.Count)) throw new InvalidDataException("Duplicate label: " + line);
                continue;
            }
            var semi = line.IndexOf(';');
            var codePart = (semi >= 0 ? line[..semi] : line).Trim();
            var commentPart = semi >= 0 ? line[(semi + 1)..].Trim() : "";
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
                    throw new InvalidDataException("Unknown instruction: " + instruction.Name);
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
            else
            {
                var operand = instruction.Operand.StartsWith('L') ? 0 : instruction.Operand.Length == 0 ? 0 : Integer(instruction.Operand);
                raw.Add(new Instr { Code = code, Operand = operand });
            }
        }
        positions.Add(raw.Count);

        int Bound(string value, bool end = false)
        {
            if (value.StartsWith('L'))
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
                if (instruction.Operand.StartsWith('L'))
                    target = instruction.Operand;
                else
                {
                    var annotated = Regex.Match(instruction.Comment, @"(?:->|→)\s*(L\d+)");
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

    private static (int PrimaryOperand, long Bits) ParseWideConstant(Logical instruction)
    {
        var opText = instruction.Operand;
        if (string.IsNullOrWhiteSpace(opText))
            throw new InvalidDataException($"{instruction.Name} requires an operand value.");

        // Backward-compatible legacy comment form: `Ldc_I8 0 ; bits64=0x...` or `Ldc_I8 0 ; = -123`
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
    private static readonly HashSet<string> Branches = ["Br", "Brtrue", "Brfalse", "Beq", "Bge", "Bgt", "Ble", "Blt", "Bne_Un", "Bge_Un", "Bgt_Un", "Ble_Un", "Blt_Un"];
}
