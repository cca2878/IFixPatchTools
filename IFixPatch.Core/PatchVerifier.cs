using System.Security.Cryptography;

namespace IFixPatch.Core;

public sealed class PatchVerifyOptions
{
    public ulong? ExpectedMagic { get; set; }
    public IReadOnlyList<string> ExtraMetadataDirectories { get; set; } = [];
    public bool RequireNonEmptyFixList { get; set; } = true;
    public bool RequireNonEmptyMethodBodies { get; set; } = true;
}

public sealed class PatchMetadataAuditSummary
{
    public string Source { get; set; } = "";
    public int Types { get; set; }
    public int ExternMethods { get; set; }
    public int Fixes { get; set; }
    public int Fields { get; set; }
    public List<MetadataAuditIssue> Errors { get; set; } = [];
    public List<ReturnTypeAmbiguity> ReturnTypeAmbiguities { get; set; } = [];
}

public sealed class PatchVerificationReport
{
    public string Patch { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public ulong Magic { get; set; }
    public bool FullyParsed { get; set; }
    public long TrailingBytes { get; set; }
    public bool ByteIdenticalRoundTrip { get; set; }
    public int Methods { get; set; }
    public int NonEmptyMethods { get; set; }
    public int ExternTypes { get; set; }
    public int ExternMethods { get; set; }
    public int Fixes { get; set; }
    public int InternalMethods { get; set; }
    public int? ExpectedInternalMethods { get; set; }
    public int NewClasses { get; set; }
    public List<VmHazard> Hazards { get; set; } = [];
    public List<PatchMetadataAuditSummary> MetadataAudits { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Standalone offline verifier for any InjectFix *.patch.bytes file against DummyDll metadata.
/// Performs structural validation, byte-identical round-trip check, VM hazard check, and
/// exact native loader metadata audits across primary and optional multi-ABI metadata directories.
/// </summary>
public static class PatchVerifier
{
    public static PatchVerificationReport Verify(
        string patchPath,
        DummyDllSource metadata,
        PatchVerifyOptions? options = null,
        string primaryMetadataLabel = "target")
    {
        options ??= new PatchVerifyOptions();
        patchPath = Path.GetFullPath(patchPath);
        if (!File.Exists(patchPath))
            throw new FileNotFoundException("Patch file does not exist.", patchPath);

        var sourceBytes = File.ReadAllBytes(patchPath);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        var patch = PatchReader.ReadFile(patchPath, metadata);
        var roundTrip = PatchWriter.WriteToBytes(patch);
        var byteIdentical = sourceBytes.AsSpan().SequenceEqual(roundTrip);

        var map = metadata.TryGetOpCodeMap();
        var errors = PatchValidation.Validate(patch, map);
        if (!patch.FullyParsed)
            errors.Add("Patch did not fully parse: " + patch.ParseNote);
        if (patch.TrailingBytes != 0)
            errors.Add($"Patch has {patch.TrailingBytes} trailing bytes.");
        if (!byteIdentical)
            errors.Add("Parse/serialize round-trip is not byte-identical.");
        if (options.ExpectedMagic is { } expectedMagic && patch.Magic != expectedMagic)
            errors.Add($"Patch magic 0x{patch.Magic:X16} != expected magic 0x{expectedMagic:X16}.");
        if (options.RequireNonEmptyFixList && patch.FixList.Count == 0)
            errors.Add("Patch fix list is empty.");

        var nonEmptyMethods = patch.Methods.Count(method => !method.IsEmpty);
        if (options.RequireNonEmptyMethodBodies && nonEmptyMethods != patch.Methods.Count)
            errors.Add($"Patch contains {patch.Methods.Count - nonEmptyMethods} empty method bodies.");

        var hazards = PatchHazardCheck.Check(patch, map);
        foreach (var hazard in hazards)
            errors.Add($"[{hazard.Rule}] {hazard.Message}");

        var audits = new List<PatchMetadataAuditSummary>();
        void RunAudit(string label, DummyDllSource auditSource, PatchFile auditedPatch)
        {
            var audit = PatchMetadataAudit.Audit(auditedPatch, auditSource);
            audits.Add(new PatchMetadataAuditSummary
            {
                Source = label,
                Types = audit.Types,
                ExternMethods = audit.ExternMethods,
                Fixes = audit.Fixes,
                Fields = audit.Fields,
                Errors = audit.Errors,
                ReturnTypeAmbiguities = audit.ReturnTypeAmbiguities,
            });
            foreach (var issue in audit.Errors)
                errors.Add($"metadata audit ({label}) [{issue.Section}#{issue.Index}] {issue.Signature}: {issue.Reason}");
        }

        RunAudit(primaryMetadataLabel, metadata, patch);
        foreach (var extraDir in options.ExtraMetadataDirectories)
        {
            var fullDir = Path.GetFullPath(extraDir);
            if (!Directory.Exists(fullDir))
                throw new DirectoryNotFoundException($"Metadata audit directory does not exist: {fullDir}");
            using var extraMetadata = new DummyDllSource(fullDir);
            var extraPatch = PatchReader.ReadFile(patchPath, extraMetadata);
            RunAudit(fullDir, extraMetadata, extraPatch);
        }

        return new PatchVerificationReport
        {
            Patch = patchPath,
            Sha256 = sha256,
            Magic = patch.Magic,
            FullyParsed = patch.FullyParsed,
            TrailingBytes = patch.TrailingBytes,
            ByteIdenticalRoundTrip = byteIdentical,
            Methods = patch.Methods.Count,
            NonEmptyMethods = nonEmptyMethods,
            ExternTypes = patch.ExternTypes.Count,
            ExternMethods = patch.ExternMethods.Count,
            Fixes = patch.FixList.Count,
            InternalMethods = patch.Methods.Count - patch.FixList.Count,
            NewClasses = patch.NewClasses.Count,
            Hazards = hazards,
            MetadataAudits = audits,
            Errors = errors,
        };
    }
}
