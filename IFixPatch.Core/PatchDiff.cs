namespace IFixPatch.Core;

public sealed record FixMethodDiff(
    string Signature,
    int LeftMethodId,
    int RightMethodId,
    int LeftInstructions,
    int RightInstructions,
    int LeftHandlers,
    int RightHandlers);

public sealed class PatchDiffReport
{
    public ulong LeftMagic { get; set; }
    public ulong RightMagic { get; set; }
    public bool MagicChanged => LeftMagic != RightMagic;
    public long? LeftBytes { get; set; }
    public long? RightBytes { get; set; }
    public long? BytesDelta => LeftBytes.HasValue && RightBytes.HasValue ? RightBytes.Value - LeftBytes.Value : null;
    public int LeftMethods { get; set; }
    public int RightMethods { get; set; }
    public int LeftNonEmptyMethods { get; set; }
    public int RightNonEmptyMethods { get; set; }
    public int LeftAnonStoreys { get; set; }
    public int RightAnonStoreys { get; set; }
    public int LeftFields { get; set; }
    public int RightFields { get; set; }
    public int LeftStaticFields { get; set; }
    public int RightStaticFields { get; set; }
    public List<string> AddedFixes { get; set; } = [];
    public List<string> RemovedFixes { get; set; } = [];
    public List<FixMethodDiff> ChangedFixes { get; set; } = [];
    public List<string> AddedNewClasses { get; set; } = [];
    public List<string> RemovedNewClasses { get; set; } = [];
    public List<string> AddedExternTypes { get; set; } = [];
    public List<string> RemovedExternTypes { get; set; } = [];
    public List<string> AddedExternMethods { get; set; } = [];
    public List<string> RemovedExternMethods { get; set; } = [];
    public List<string> AddedStrings { get; set; } = [];
    public List<string> RemovedStrings { get; set; } = [];

    public bool HasDifferences =>
        MagicChanged ||
        AddedFixes.Count != 0 || RemovedFixes.Count != 0 || ChangedFixes.Count != 0 ||
        AddedNewClasses.Count != 0 || RemovedNewClasses.Count != 0 ||
        AddedExternTypes.Count != 0 || RemovedExternTypes.Count != 0 ||
        AddedExternMethods.Count != 0 || RemovedExternMethods.Count != 0 ||
        AddedStrings.Count != 0 || RemovedStrings.Count != 0 ||
        LeftNonEmptyMethods != RightNonEmptyMethods ||
        LeftAnonStoreys != RightAnonStoreys ||
        LeftFields != RightFields ||
        LeftStaticFields != RightStaticFields;
}

/// <summary>Computes a structural and method-level diff between two IFix patches.</summary>
public static class PatchDiff
{
    public static PatchDiffReport Compare(
        PatchFile left,
        OpCodeMap leftMap,
        PatchFile right,
        OpCodeMap rightMap,
        long? leftBytes = null,
        long? rightBytes = null)
    {
        var leftDis = new Disassembler(left, leftMap);
        var rightDis = new Disassembler(right, rightMap);

        var report = new PatchDiffReport
        {
            LeftMagic = left.Magic,
            RightMagic = right.Magic,
            LeftBytes = leftBytes,
            RightBytes = rightBytes,
            LeftMethods = left.Methods.Count,
            RightMethods = right.Methods.Count,
            LeftNonEmptyMethods = left.Methods.Count(m => !m.IsEmpty),
            RightNonEmptyMethods = right.Methods.Count(m => !m.IsEmpty),
            LeftAnonStoreys = left.AnonStoreys.Count,
            RightAnonStoreys = right.AnonStoreys.Count,
            LeftFields = left.Fields.Count,
            RightFields = right.Fields.Count,
            LeftStaticFields = left.StaticFields.Count,
            RightStaticFields = right.StaticFields.Count,
        };

        var leftFixes = left.FixList.ToDictionary(fx => leftDis.FormatSig(fx.Method), fx => fx, StringComparer.Ordinal);
        var rightFixes = right.FixList.ToDictionary(fx => rightDis.FormatSig(fx.Method), fx => fx, StringComparer.Ordinal);

        report.AddedFixes = rightFixes.Keys.Except(leftFixes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        report.RemovedFixes = leftFixes.Keys.Except(rightFixes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        foreach (var sig in leftFixes.Keys.Intersect(rightFixes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var lfx = leftFixes[sig];
            var rfx = rightFixes[sig];
            var lm = lfx.MethodId >= 0 && lfx.MethodId < left.Methods.Count ? left.Methods[lfx.MethodId] : null;
            var rm = rfx.MethodId >= 0 && rfx.MethodId < right.Methods.Count ? right.Methods[rfx.MethodId] : null;
            var lBody = lm is null ? "" : NormalizeBody(leftDis, lm, leftMap);
            var rBody = rm is null ? "" : NormalizeBody(rightDis, rm, rightMap);
            if (!StringComparer.Ordinal.Equals(lBody, rBody))
            {
                report.ChangedFixes.Add(new FixMethodDiff(
                    sig,
                    lfx.MethodId,
                    rfx.MethodId,
                    lm?.Code.Count ?? 0,
                    rm?.Code.Count ?? 0,
                    lm?.Handlers.Count ?? 0,
                    rm?.Handlers.Count ?? 0));
            }
        }

        DiffSet(left.NewClasses, right.NewClasses, report.AddedNewClasses, report.RemovedNewClasses);
        DiffSet(left.ExternTypes, right.ExternTypes, report.AddedExternTypes, report.RemovedExternTypes);
        DiffSet(
            left.ExternMethods.Select(leftDis.FormatSig),
            right.ExternMethods.Select(rightDis.FormatSig),
            report.AddedExternMethods,
            report.RemovedExternMethods);
        DiffSet(left.InternStrings, right.InternStrings, report.AddedStrings, report.RemovedStrings);

        return report;
    }

    private static string NormalizeBody(Disassembler disassembler, IFixMethod method, OpCodeMap map)
    {
        if (!map.IsEmpty)
            return disassembler.Format(method);
        return string.Join(";", method.Code.Select(ins => $"{ins.Code}:{ins.Operand}")) + "|" +
               string.Join(";", method.Handlers.Select(eh => $"{eh.HandlerType}:{eh.CatchTypeId}:{eh.TryStart}:{eh.TryEnd}:{eh.HandlerStart}:{eh.HandlerEnd}"));
    }

    private static void DiffSet(IEnumerable<string> left, IEnumerable<string> right, List<string> added, List<string> removed)
    {
        var leftSet = left.ToHashSet(StringComparer.Ordinal);
        var rightSet = right.ToHashSet(StringComparer.Ordinal);
        added.AddRange(rightSet.Except(leftSet, StringComparer.Ordinal).Order(StringComparer.Ordinal));
        removed.AddRange(leftSet.Except(rightSet, StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }
}
