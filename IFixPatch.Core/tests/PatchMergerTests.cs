namespace IFixPatch.Core.Tests;

public sealed class PatchMergerTests
{
    [Fact]
    public void MergesDisjointPatchesRemappingAllSideTablesAndInstructionOperands()
    {
        var map = PatchTestData.Map();

        // Patch A: fix method#0 calling helper method#1, reading string#0, staticField#0, anonStorey#0
        var a = PatchTestData.Patch();
        a.InternStrings.Add("from-A");
        a.StaticFields.Add(new StaticFieldEntry { FieldTypeId = 1, CctorId = -1 });
        a.Fields.Add(new FieldEntry { IsNew = false, DeclaringTypeId = 0, Name = "SharedField" });
        a.AnonStoreys.Add(new AnonStorey { CtorId = 1, CtorParamNum = 0, FieldTypes = [0], VTable = [-1] });
        a.Methods[0].Code =
        [
            PatchTestData.Op("StackSpace", 2),
            PatchTestData.Op("Ldstr", 0),
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Ldsfld", -1), // VM staticField#0
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Newanon", 0),
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Call", 1), // method#1
            PatchTestData.Op("Ret", 1),
        ];
        a.Methods.Add(new IFixMethod
        {
            Id = 1,
            Code = [PatchTestData.Op("StackSpace", 1), PatchTestData.Op("Ldc_I4", 11), PatchTestData.Op("Ret", 1)],
        });

        // Patch B: fix another method calling its own helper#1, string#0, staticField#0, anonStorey#0, shared existing field
        var b = PatchTestData.Patch();
        b.ExternTypes.Add("Example.Extra, Synthetic");
        b.InternStrings.Add("from-B");
        b.StaticFields.Add(new StaticFieldEntry { FieldTypeId = 1, CctorId = -1 });
        b.Fields.Add(new FieldEntry { IsNew = false, DeclaringTypeId = 0, Name = "SharedField" });
        b.Fields.Add(new FieldEntry { IsNew = true, DeclaringTypeId = 2, Name = "NewOnExtra", FieldTypeId = 1, CctorId = -1 });
        b.AnonStoreys.Add(new AnonStorey { CtorId = 1, CtorParamNum = 0, FieldTypes = [0], VTable = [-1] });
        b.NewClasses.Add("Example.AddedByB, Synthetic");
        b.FixList[0] = new FixEntry { MethodId = 0, Method = new ExternMethodSig { DeclaringTypeId = 2, Name = "Second" } };
        b.Methods[0].Code =
        [
            PatchTestData.Op("StackSpace", 2),
            PatchTestData.Op("Ldstr", 0),
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Ldsfld", -1), // VM staticField#0 -> should become -2 (staticField#1)
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Ldfld", 0),  // SharedField -> deduplicated at 0
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Ldfld", 1),  // NewOnExtra -> remapped to 1
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Newanon", 0), // storey#0 -> remapped to 1
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Call", 1),    // helper#1 -> remapped to method#3
            PatchTestData.Op("Ret", 1),
        ];
        b.Methods.Add(new IFixMethod
        {
            Id = 1,
            Code = [PatchTestData.Op("StackSpace", 1), PatchTestData.Op("Ldc_I4", 22), PatchTestData.Op("Ret", 1)],
        });

        var result = PatchMerger.Merge([a, b], map);
        var merged = result.Merged;

        Assert.Empty(result.OverriddenFixes);
        Assert.Equal(2, merged.FixList.Count);
        Assert.Equal(4, merged.Methods.Count);
        Assert.Equal(["from-A", "from-B"], merged.InternStrings);
        Assert.Equal(2, merged.StaticFields.Count);
        Assert.Equal(2, merged.Fields.Count); // SharedField deduplicated + NewOnExtra
        Assert.Equal(2, merged.AnonStoreys.Count);
        Assert.Equal(["Example.AddedByB, Synthetic"], merged.NewClasses);

        // Verify patch B's instructions were remapped properly
        var bEntry = merged.Methods[2];
        Assert.Equal(1, bEntry.Code[1].Operand);  // Ldstr "from-B"
        Assert.Equal(-2, bEntry.Code[3].Operand); // Ldsfld vmStatic#1
        Assert.Equal(0, bEntry.Code[5].Operand);  // Ldfld SharedField (deduped)
        Assert.Equal(1, bEntry.Code[7].Operand);  // Ldfld NewOnExtra
        Assert.Equal(1, bEntry.Code[9].Operand);  // Newanon storey#1
        Assert.Equal(3, bEntry.Code[11].Operand); // Call method#3
        Assert.Equal(3, merged.AnonStoreys[1].CtorId);

        // Round-trip binary validation
        var bytes = PatchWriter.WriteToBytes(merged);
        using var stream = new MemoryStream(bytes);
        var reread = new PatchReader(stream).Read();
        Assert.True(reread.FullyParsed);
        Assert.Equal(0, reread.TrailingBytes);
        Assert.Empty(PatchValidation.Validate(reread, map));
    }

    [Fact]
    public void RejectsFixConflictByDefaultAndAllowsPreferLaterOverride()
    {
        var map = PatchTestData.Map();
        var a = PatchTestData.Patch();
        var b = PatchTestData.Patch();
        b.Methods[0].Code[1] = PatchTestData.Op("Ldc_I4", 99);

        var error = Assert.Throws<InvalidDataException>(() => PatchMerger.Merge([a, b], map));
        Assert.Contains("Fix conflict", error.Message);

        var overridden = PatchMerger.Merge([a, b], map, new PatchMergeOptions
        {
            ConflictPolicy = PatchMergeConflictPolicy.PreferLater,
        });
        Assert.Single(overridden.OverriddenFixes);
        var fix = Assert.Single(overridden.Merged.FixList);
        Assert.Equal(99, overridden.Merged.Methods[fix.MethodId].Code[1].Operand);
    }

    [Fact]
    public void RejectsIncompatibleMagicAndConflictingNewClasses()
    {
        var map = PatchTestData.Map();
        var a = PatchTestData.Patch();
        var b = PatchTestData.Patch();
        b.Magic = 0x999;
        Assert.Throws<InvalidDataException>(() => PatchMerger.Merge([a, b], map));

        b.Magic = a.Magic;
        b.FixList[0] = new FixEntry { MethodId = 0, Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Other" } };
        a.NewClasses.Add("Example.Same, Synthetic");
        b.NewClasses.Add("Example.Same, Synthetic");
        var clsErr = Assert.Throws<InvalidDataException>(() => PatchMerger.Merge([a, b], map));
        Assert.Contains("Conflicting new class", clsErr.Message);
    }
}
