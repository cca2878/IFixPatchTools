namespace IFixPatch.Core;

public sealed record VmHazard(
    int MethodId,
    string Rule,
    string Message,
    int? OuterHandlerIndex = null,
    int? InnerHandlerIndex = null);

/// <summary>
/// Checks IFix VM runtime semantic hazards in decoded patch methods:
/// unsupported exception handler kinds (filter/fault), nested finally inside finally
/// (single leavePoint per frame), and opcodes unhandled by upstream VirtualMachine.Execute.
/// Separate from <see cref="PatchValidation"/> so lossless inspection and round-trip tools
/// remain able to process arbitrary binary patches.
/// </summary>
public static class PatchHazardCheck
{
    /// <summary>
    /// Canonical IFix.Core.Code mnemonics that exist in Instruction.cs but have no case
    /// in upstream VirtualMachine.Execute (falling into default NotImplementedException).
    /// </summary>
    public static readonly IReadOnlySet<string> UnsupportedVmOpcodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Break", "Jmp", "Cpobj", "Conv_Ovf_U_Un", "Refanyval", "Ckfinite",
        "Sub_Ovf", "Sub_Ovf_Un", "Arglist", "Localloc", "Endfilter",
        "Unaligned", "Tail", "Cpblk", "Initblk", "No", "Readonly",
    };

    public static List<VmHazard> Check(PatchFile patch) => Check(patch, null);

    public static List<VmHazard> Check(PatchFile patch, OpCodeMap? map)
    {
        var hazards = new List<VmHazard>();
        foreach (var method in patch.Methods)
        {
            if (method.IsEmpty) continue;

            if (map is not null && !map.IsEmpty)
                CheckUnsupportedOpcodes(method, map, hazards);

            if (method.Handlers.Count == 0) continue;
            var handlers = method.Handlers;
            for (var i = 0; i < handlers.Count; i++)
            {
                var handler = handlers[i];
                if (handler.HandlerType is 1 or 4)
                {
                    var kind = handler.HandlerType == 1 ? "filter" : "fault";
                    hazards.Add(new(
                        method.Id,
                        "unsupported-eh-kind",
                        $"method#{method.Id}: handler #{i} uses {kind}, which the IFix VM does not execute.",
                        OuterHandlerIndex: i));
                }
            }

            for (var outerIndex = 0; outerIndex < handlers.Count; outerIndex++)
            {
                var outer = handlers[outerIndex];
                if (outer.HandlerType != 2) continue;
                var outerEnd = outer.HandlerEnd == -1 ? method.Code.Count : outer.HandlerEnd;
                for (var innerIndex = 0; innerIndex < handlers.Count; innerIndex++)
                {
                    if (innerIndex == outerIndex) continue;
                    var inner = handlers[innerIndex];
                    if (inner.HandlerType != 2) continue;
                    if (outer.HandlerStart >= 0 &&
                        outer.HandlerStart <= inner.TryStart &&
                        inner.TryStart < inner.TryEnd &&
                        inner.TryEnd <= outerEnd)
                    {
                        hazards.Add(new(
                            method.Id,
                            "nested-finally",
                            $"method#{method.Id}: finally handler #{innerIndex} try region [{inner.TryStart}..{inner.TryEnd}) " +
                            $"lies inside finally handler #{outerIndex} [{outer.HandlerStart}..{outerEnd}); " +
                            "the IFix VM keeps a single leavePoint per frame, so inner Leave/Endfinally corrupts the outer continuation. " +
                            "Move the inner protected block into a separate helper method.",
                            OuterHandlerIndex: outerIndex,
                            InnerHandlerIndex: innerIndex));
                    }
                }
            }
        }
        return hazards;
    }

    private static void CheckUnsupportedOpcodes(IFixMethod method, OpCodeMap map, List<VmHazard> hazards)
    {
        var code = method.Code;
        var reported = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < code.Count; i++)
        {
            if (!map.TryName(code[i].Code, out var name) || name is null)
                continue;
            if (name is "Ldc_I8" or "Ldc_R8")
            {
                i++;
                continue;
            }
            if (name == "Switch")
            {
                var count = code[i].Operand;
                if (count > 0)
                {
                    var slots = (int)(((long)count + 1) / 2);
                    if (slots <= code.Count - i - 1)
                        i += slots;
                }
                continue;
            }
            if (UnsupportedVmOpcodes.Contains(name) && reported.Add(name))
            {
                hazards.Add(new(
                    method.Id,
                    "unsupported-vm-opcode",
                    $"method#{method.Id} @pc={i}: opcode '{name}' is not implemented by upstream IFix VirtualMachine.Execute."));
            }
        }
    }
}
