namespace IFixPatch.Core;

public sealed record VmHazard(
    int MethodId,
    string Rule,
    string Message,
    int? OuterHandlerIndex = null,
    int? InnerHandlerIndex = null);

/// <summary>
/// Checks IFix VM runtime semantic hazards in decoded patch methods.
/// Separate from <see cref="PatchValidation"/> so lossless inspection and round-trip tools
/// remain able to process arbitrary binary patches.
/// </summary>
public static class PatchHazardCheck
{
    public static List<VmHazard> Check(PatchFile patch)
    {
        var hazards = new List<VmHazard>();
        foreach (var method in patch.Methods)
        {
            if (method.IsEmpty || method.Handlers.Count == 0) continue;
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
}
