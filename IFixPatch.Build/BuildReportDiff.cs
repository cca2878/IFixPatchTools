namespace IFixPatch.Build;

public sealed record BindingSlotChange(string Target, int LeftSlot, int RightSlot);
public sealed record BindingInstructionChange(string Target, int LeftInstructions, int RightInstructions, int Delta);

public sealed class BuildBindingsDiff
{
    public int LeftCount { get; set; }
    public int RightCount { get; set; }
    public List<string> Added { get; set; } = [];
    public List<string> Removed { get; set; } = [];
    public List<BindingSlotChange> SlotChanges { get; set; } = [];
    public List<BindingInstructionChange> InstructionChanges { get; set; } = [];
}

public sealed class BuildHelpersDiff
{
    public int LeftCount { get; set; }
    public int RightCount { get; set; }
    public int Delta { get; set; }
    public List<string> Added { get; set; } = [];
    public List<string> Removed { get; set; } = [];
}

public sealed class BuildNewTypesDiff
{
    public int LeftCount { get; set; }
    public int RightCount { get; set; }
    public List<string> Added { get; set; } = [];
    public List<string> Removed { get; set; } = [];
}

public sealed class BuildStackDiff
{
    public int LeftSlots { get; set; }
    public int RightSlots { get; set; }
    public int DeltaSlots { get; set; }
    public double LeftPercent { get; set; }
    public double RightPercent { get; set; }
    public int LeftLimit { get; set; }
    public int RightLimit { get; set; }
}

public sealed class BuildGenericsDiff
{
    public int LeftCount { get; set; }
    public int RightCount { get; set; }
    public List<string> Added { get; set; } = [];
    public List<string> Removed { get; set; } = [];
    public List<string> NewlyUnproven { get; set; } = [];
}

public sealed class BuildDiagnosticsDiff
{
    public int LeftCount { get; set; }
    public int RightCount { get; set; }
    public int LeftFails { get; set; }
    public int RightFails { get; set; }
}

public sealed class BuildReportDiffResult
{
    public string Left { get; set; } = "";
    public string Right { get; set; } = "";
    public BuildBindingsDiff Bindings { get; set; } = new();
    public BuildHelpersDiff Helpers { get; set; } = new();
    public BuildNewTypesDiff NewTypes { get; set; } = new();
    public BuildStackDiff EvaluationStack { get; set; } = new();
    public BuildGenericsDiff GenericInstances { get; set; } = new();
    public BuildDiagnosticsDiff Diagnostics { get; set; } = new();
}

public static class BuildReportDiff
{
    public static BuildReportDiffResult CompareFiles(string leftReportPath, string rightReportPath)
    {
        leftReportPath = Path.GetFullPath(leftReportPath);
        rightReportPath = Path.GetFullPath(rightReportPath);
        var left = SourceBuilderJson.Load<BuildReport>(leftReportPath);
        var right = SourceBuilderJson.Load<BuildReport>(rightReportPath);
        return Compare(left, right, leftReportPath, rightReportPath);
    }

    public static BuildReportDiffResult Compare(BuildReport left, BuildReport right, string leftPath = "", string rightPath = "")
    {
        var leftBindings = left.Bindings.ToDictionary(b => b.Target, b => b, StringComparer.Ordinal);
        var rightBindings = right.Bindings.ToDictionary(b => b.Target, b => b, StringComparer.Ordinal);

        var addedBindings = rightBindings.Keys.Except(leftBindings.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedBindings = leftBindings.Keys.Except(rightBindings.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var slotChanges = leftBindings.Keys.Intersect(rightBindings.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(target => leftBindings[target].NativeSlot != rightBindings[target].NativeSlot)
            .Select(target => new BindingSlotChange(target, leftBindings[target].NativeSlot, rightBindings[target].NativeSlot))
            .ToList();
        var instructionChanges = leftBindings.Keys.Intersect(rightBindings.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(target => leftBindings[target].ResultInstructionCount != rightBindings[target].ResultInstructionCount)
            .Select(target => new BindingInstructionChange(
                target,
                leftBindings[target].ResultInstructionCount,
                rightBindings[target].ResultInstructionCount,
                rightBindings[target].ResultInstructionCount - leftBindings[target].ResultInstructionCount))
            .ToList();

        var leftHelpers = left.Helpers.Select(h => h.Implementation).ToHashSet(StringComparer.Ordinal);
        var rightHelpers = right.Helpers.Select(h => h.Implementation).ToHashSet(StringComparer.Ordinal);
        var addedHelpers = rightHelpers.Except(leftHelpers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedHelpers = leftHelpers.Except(rightHelpers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var leftTypes = left.NewTypes.ToHashSet(StringComparer.Ordinal);
        var rightTypes = right.NewTypes.ToHashSet(StringComparer.Ordinal);
        var addedNewTypes = rightTypes.Except(leftTypes, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedNewTypes = leftTypes.Except(rightTypes, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var leftGenerics = left.GenericInstances.ToDictionary(g => g.Instance, g => g, StringComparer.Ordinal);
        var rightGenerics = right.GenericInstances.ToDictionary(g => g.Instance, g => g, StringComparer.Ordinal);
        var addedGenerics = rightGenerics.Keys.Except(leftGenerics.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedGenerics = leftGenerics.Keys.Except(rightGenerics.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var newlyUnprovenGenerics = addedGenerics.Where(name => !rightGenerics[name].Proven).ToList();

        return new BuildReportDiffResult
        {
            Left = leftPath,
            Right = rightPath,
            Bindings = new BuildBindingsDiff
            {
                LeftCount = left.Bindings.Count,
                RightCount = right.Bindings.Count,
                Added = addedBindings,
                Removed = removedBindings,
                SlotChanges = slotChanges,
                InstructionChanges = instructionChanges,
            },
            Helpers = new BuildHelpersDiff
            {
                LeftCount = left.Helpers.Count,
                RightCount = right.Helpers.Count,
                Delta = right.Helpers.Count - left.Helpers.Count,
                Added = addedHelpers,
                Removed = removedHelpers,
            },
            NewTypes = new BuildNewTypesDiff
            {
                LeftCount = left.NewTypes.Count,
                RightCount = right.NewTypes.Count,
                Added = addedNewTypes,
                Removed = removedNewTypes,
            },
            EvaluationStack = new BuildStackDiff
            {
                LeftSlots = left.Size.DeepestChainSlots,
                RightSlots = right.Size.DeepestChainSlots,
                DeltaSlots = right.Size.DeepestChainSlots - left.Size.DeepestChainSlots,
                LeftPercent = left.Size.DeepestChainPercent,
                RightPercent = right.Size.DeepestChainPercent,
                LeftLimit = left.Size.EvaluationStackLimit,
                RightLimit = right.Size.EvaluationStackLimit,
            },
            GenericInstances = new BuildGenericsDiff
            {
                LeftCount = left.GenericInstances.Count,
                RightCount = right.GenericInstances.Count,
                Added = addedGenerics,
                Removed = removedGenerics,
                NewlyUnproven = newlyUnprovenGenerics,
            },
            Diagnostics = new BuildDiagnosticsDiff
            {
                LeftCount = left.Diagnostics.Count,
                RightCount = right.Diagnostics.Count,
                LeftFails = left.Diagnostics.Count(d => d.Severity == "fail"),
                RightFails = right.Diagnostics.Count(d => d.Severity == "fail"),
            },
        };
    }
}
