namespace IFixPatch.Build;

public sealed record TargetSlotChange(string Signature, int? LeftSlot, int? RightSlot);

public sealed record TargetFieldChange(
    string DeclaringType,
    string Name,
    string LeftFieldType,
    string RightFieldType,
    string LeftVisibility,
    string RightVisibility);

public sealed record ManifestBindingImpact(
    string Target,
    string Status,
    int? LeftSlot,
    int? RightSlot,
    int? ExpectedSlot);

public sealed class TargetDiffReport
{
    public string LeftProfile { get; set; } = "";
    public string RightProfile { get; set; } = "";
    public string LeftTargetIdentity { get; set; } = "";
    public string RightTargetIdentity { get; set; } = "";
    public ulong? LeftMagic { get; set; }
    public ulong? RightMagic { get; set; }
    public bool MagicChanged => LeftMagic != RightMagic;
    public int LeftMethodCount { get; set; }
    public int RightMethodCount { get; set; }
    public List<string> AddedMethods { get; set; } = [];
    public List<string> RemovedMethods { get; set; } = [];
    public List<TargetSlotChange> SlotChanges { get; set; } = [];
    public List<string> AddedFields { get; set; } = [];
    public List<string> RemovedFields { get; set; } = [];
    public List<TargetFieldChange> ChangedFields { get; set; } = [];
    public List<string> AddedBridges { get; set; } = [];
    public List<string> RemovedBridges { get; set; } = [];
    public List<string> AddedWrappers { get; set; } = [];
    public List<string> RemovedWrappers { get; set; } = [];
    public List<ManifestBindingImpact>? ManifestImpacts { get; set; }
    public bool HasManifestBreakages => ManifestImpacts?.Any(i => i.Status is "MissingInRight" or "SlotUnmapped" or "ExpectedSlotMismatch") == true;
}

/// <summary>
/// Compares two host targets across game versions: assembly identity, methods, IDMAP slot drift,
/// fields, interface bridges, delegate wrapper signatures, and optional patch manifest impact.
/// </summary>
public static class TargetDiff
{
    public static TargetDiffReport Compare(PreparedProfile left, PreparedProfile right, PatchManifest? manifest = null)
    {
        BuildPipeline.ValidatePrepared(left);
        BuildPipeline.ValidatePrepared(right);

        var leftCatalog = BuildJson.Load<AssemblyCatalog>(left.CatalogPath);
        var rightCatalog = BuildJson.Load<AssemblyCatalog>(right.CatalogPath);
        var leftFields = BuildJson.Load<FieldCatalog>(left.FieldCatalogPath);
        var rightFields = BuildJson.Load<FieldCatalog>(right.FieldCatalogPath);
        var leftLayout = InjectionLayout.Load(left);
        var rightLayout = InjectionLayout.Load(right);

        var leftSlots = BuildSlotMap(leftCatalog);
        var rightSlots = BuildSlotMap(rightCatalog);

        var addedMethods = rightSlots.Keys.Except(leftSlots.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedMethods = leftSlots.Keys.Except(rightSlots.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var slotChanges = leftSlots.Keys.Intersect(rightSlots.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(sig => leftSlots[sig] != rightSlots[sig])
            .Select(sig => new TargetSlotChange(sig, leftSlots[sig], rightSlots[sig]))
            .ToList();

        var leftFieldMap = BuildFieldMap(leftFields);
        var rightFieldMap = BuildFieldMap(rightFields);
        var addedFields = rightFieldMap.Keys.Except(leftFieldMap.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedFields = leftFieldMap.Keys.Except(rightFieldMap.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var changedFields = leftFieldMap.Keys.Intersect(rightFieldMap.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(key => leftFieldMap[key].FieldType != rightFieldMap[key].FieldType ||
                          leftFieldMap[key].Visibility != rightFieldMap[key].Visibility)
            .Select(key =>
            {
                var l = leftFieldMap[key];
                var r = rightFieldMap[key];
                return new TargetFieldChange(l.DeclaringType, l.Name, l.FieldType, r.FieldType, l.Visibility, r.Visibility);
            })
            .ToList();

        var leftBridges = (leftLayout.BridgeInterfaces ?? []).ToHashSet(StringComparer.Ordinal);
        var rightBridges = (rightLayout.BridgeInterfaces ?? []).ToHashSet(StringComparer.Ordinal);
        var addedBridges = rightBridges.Except(leftBridges, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedBridges = leftBridges.Except(rightBridges, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var leftWrappers = (leftLayout.DynamicWrappers ?? []).Select(FormatWrapperSignature).ToHashSet(StringComparer.Ordinal);
        var rightWrappers = (rightLayout.DynamicWrappers ?? []).Select(FormatWrapperSignature).ToHashSet(StringComparer.Ordinal);
        var addedWrappers = rightWrappers.Except(leftWrappers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var removedWrappers = leftWrappers.Except(rightWrappers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        List<ManifestBindingImpact>? impacts = null;
        if (manifest is not null)
        {
            impacts = [];
            foreach (var binding in manifest.Patches)
            {
                var hasLeft = leftSlots.TryGetValue(binding.Target, out var lSlot);
                var hasRight = rightSlots.TryGetValue(binding.Target, out var rSlot);
                string status;
                if (!hasRight) status = "MissingInRight";
                else if (rSlot is null) status = "SlotUnmapped";
                else if (binding.ExpectedSlot is { } exp && rSlot != exp) status = "ExpectedSlotMismatch";
                else if (hasLeft && lSlot != rSlot) status = "SlotMoved";
                else status = "Unchanged";

                impacts.Add(new ManifestBindingImpact(binding.Target, status, hasLeft ? lSlot : null, hasRight ? rSlot : null, binding.ExpectedSlot));
            }
        }

        return new TargetDiffReport
        {
            LeftProfile = left.Name,
            RightProfile = right.Name,
            LeftTargetIdentity = left.TargetAssemblyIdentity,
            RightTargetIdentity = right.TargetAssemblyIdentity,
            LeftMagic = left.KnownPatchMagic,
            RightMagic = right.KnownPatchMagic,
            LeftMethodCount = leftCatalog.Methods.Count,
            RightMethodCount = rightCatalog.Methods.Count,
            AddedMethods = addedMethods,
            RemovedMethods = removedMethods,
            SlotChanges = slotChanges,
            AddedFields = addedFields,
            RemovedFields = removedFields,
            ChangedFields = changedFields,
            AddedBridges = addedBridges,
            RemovedBridges = removedBridges,
            AddedWrappers = addedWrappers,
            RemovedWrappers = removedWrappers,
            ManifestImpacts = impacts,
        };
    }

    private static Dictionary<string, int?> BuildSlotMap(AssemblyCatalog catalog)
    {
        var idMap = catalog.IdMap.ToDictionary(e => e.Field, e => e.Slot, StringComparer.Ordinal);
        var result = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var entry in catalog.Methods)
            result[entry.Signature] = TryResolveSlot(entry, idMap);
        return result;
    }

    private static int? TryResolveSlot(MethodCatalogEntry entry, Dictionary<string, int> idMap)
    {
        var sep = entry.Signature.IndexOf("::", StringComparison.Ordinal);
        var space = entry.Signature.IndexOf(' ');
        if (sep < 0 || space < 0 || space >= sep) return null;
        var declaringType = entry.Signature[(space + 1)..sep];
        var openParen = entry.Signature.IndexOf('(', sep + 2);
        if (openParen < 0) return null;
        var methodName = entry.Signature[(sep + 2)..openParen];
        var fieldName = declaringType.Replace('.', '-').Replace('/', '-') + "-" + methodName + (entry.IdTag ?? 0);
        return idMap.TryGetValue(fieldName, out var slot) ? slot : null;
    }

    private static Dictionary<string, (string DeclaringType, string Name, string FieldType, string Visibility)> BuildFieldMap(FieldCatalog catalog)
    {
        var result = new Dictionary<string, (string, string, string, string)>(StringComparer.Ordinal);
        foreach (var type in catalog.Types)
            foreach (var field in type.Fields)
                result[$"{type.Type}::{field.Name}"] = (type.Type, field.Name, field.FieldType, field.Visibility);
        return result;
    }

    private static string FormatWrapperSignature(DynamicWrapperSignature wrapper)
    {
        var parms = string.Join(", ", wrapper.Parameters.Select(p =>
            $"{(p.IsOut ? "out " : p.IsIn ? "in " : "")}{p.Type}"));
        return $"{wrapper.ReturnType} ({parms})";
    }
}
