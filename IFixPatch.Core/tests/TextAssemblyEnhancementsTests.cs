using IFixPatch.Core.IR;

namespace IFixPatch.Core.Tests;

public sealed class TextAssemblyEnhancementsTests
{
    [Fact]
    public void FirstClassOperandsAssembleWithoutCommentsForBranchesSwitchAndWideConstants()
    {
        var basePatch = PatchTestData.Patch();
        const string text = """
            .method #0
            StackSpace 1
            Ldc_I8 -9223372036854775808
            Pop
            Ldc_R8 -1.5
            Pop
            Ldc_R4 1.5f
            Pop
            Ldc_I4 0
            Switch [L0001, L0002]
            L0001:
            Br L0002
            L0002:
            Ret 0
            """;

        var assembled = PatchTextAssembly.Assemble(text, basePatch, PatchTestData.Map());
        var rendered = PatchTextAssembly.Disassemble(assembled, PatchTestData.Map());
        Assert.DoesNotContain(".meta ", rendered);
        Assert.DoesNotContain(".opcode_map ", rendered);
        Assert.DoesNotContain(".extern_types ", rendered);
        Assert.Contains("; fix: Example.Calculator::Value()", rendered);
        Assert.Contains("StackSpace     locals=0 maxStack=1", rendered);
        Assert.Contains("Ldc_I8         -9223372036854775808", rendered);
        Assert.Contains("Ldc_R8         -1.5", rendered);
        Assert.Contains("Ldc_R4         1.5f", rendered);
        Assert.Contains("Switch         [L0012, L0013]", rendered);
        Assert.Contains("Br             L0013", rendered);

        // Strip every comment and verify it still round-trips byte-identically!
        var commentFree = string.Join('\n', rendered.Split('\n').Select(line =>
        {
            if (line.TrimStart().StartsWith(';')) return "";
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(".intern_strings ", StringComparison.Ordinal) ||
                trimmed.StartsWith('#'))
                return line;
            var semi = line.IndexOf(';');
            return semi >= 0 ? line[..semi] : line;
        }));
        var rebuilt = PatchTextAssembly.Assemble(commentFree, basePatch, PatchTestData.Map());
        Assert.Equal(PatchWriter.WriteToBytes(assembled), PatchWriter.WriteToBytes(rebuilt));
    }

    [Fact]
    public void PartialMethodDisassembleAndReassemblePreservesUnmentionedMethods()
    {
        var patch = PatchTestData.Patch();
        patch.InternStrings.Add("existing");
        patch.Methods.Add(new IFixMethod
        {
            Id = 1,
            Code = [PatchTestData.Op("StackSpace", 1), PatchTestData.Op("Ldc_I4", 99), PatchTestData.Op("Ret", 1)],
        });
        patch.FixList.Add(new FixEntry
        {
            MethodId = 1,
            Method = new ExternMethodSig { DeclaringTypeId = 0, Name = "Second" },
        });

        var partial = PatchTextAssembly.Disassemble(patch, PatchTestData.Map(), new DisassembleOptions
        {
            MethodPatterns = ["Second"],
        });
        Assert.DoesNotContain(".meta ", partial);
        Assert.DoesNotContain(".intern_strings ", partial);
        Assert.DoesNotContain(".method #0", partial);
        Assert.Contains("; fix: Example.Calculator::Second()", partial);
        Assert.Contains(".method #1", partial);

        var edited = partial.Replace("99", "123");
        var rebuilt = PatchTextAssembly.Assemble(edited, patch, PatchTestData.Map());
        Assert.Equal(42, rebuilt.Methods[0].Code[1].Operand);
        Assert.Equal(123, rebuilt.Methods[1].Code[1].Operand);
        Assert.Equal(["existing"], rebuilt.InternStrings);
    }

    [Fact]
    public void SemanticOperandsAndInlineStringAutoInterningRoundTripLosslessly()
    {
        var patch = PatchTestData.Patch();
        patch.InternStrings.Add("existing");
        patch.ExternMethods.Add(new ExternMethodSig { DeclaringTypeId = 0, Name = "Helper" });
        patch.Fields.Add(new FieldEntry { DeclaringTypeId = 0, Name = "Count", IsNew = false });
        patch.StaticFields.Add(new StaticFieldEntry { FieldTypeId = 0, CctorId = -1 });
        patch.AnonStoreys.Add(new AnonStorey { CtorId = 0, FieldTypes = [0, 0], VTable = [-1, -1, -1, 0] });

        const string text = """
            .method #0
                StackSpace     locals=3 maxStack=7
                Ldstr          "existing"
                Pop            0
                Ldstr          "new; with semicolon\nline2"
                Pop            0
                Ldc_R4         1.5f
                Pop            0
                Ldc_R4         bits32:0x7FC00001
                Pop            0
                Ldfld          field#0
                Pop            0
                Ldfld          storeyField[1]
                Pop            0
                Ldsfld         vmStaticField[0]
                Pop            0
                Call           method#0 argc=2
                CallExtern     extern#0 argc=1
                Callvirtvirt   vtable[3] argc=4
                Newanon        anonStorey#0
                Pop            0
                Ldtype         type#0
                Pop            0
                Br             done
              done:
                Ret            0
            """;

        var rebuilt = PatchTextAssembly.Assemble(text, patch, PatchTestData.Map());
        Assert.Equal(["existing", "new; with semicolon\nline2"], rebuilt.InternStrings);
        var code = rebuilt.Methods[0].Code;
        Assert.Equal((3 << 16) | 7, code[0].Operand);
        Assert.Equal(0, code[1].Operand); // reused existing string index 0
        Assert.Equal(1, code[3].Operand); // auto-interned new string index 1
        Assert.Equal(BitConverter.SingleToInt32Bits(1.5f), code[5].Operand);
        Assert.Equal(0x7FC00001, code[7].Operand);
        Assert.Equal(0, code[9].Operand);
        Assert.Equal(-2, code[11].Operand); // storeyField[1]
        Assert.Equal(-1, code[13].Operand); // vmStaticField[0]
        Assert.Equal((2 << 16) | 0, code[15].Operand);
        Assert.Equal((1 << 16) | 0, code[16].Operand);
        Assert.Equal((4 << 16) | 3, code[17].Operand);
        Assert.Equal(0, code[18].Operand);
        Assert.Equal(0, code[20].Operand);

        var rendered = PatchTextAssembly.Disassemble(rebuilt, PatchTestData.Map());
        Assert.Contains("StackSpace     locals=3 maxStack=7", rendered);
        Assert.Contains("Ldstr          str#1   ; \"new; with semicolon\\nline2\"", rendered);
        Assert.Contains("Ldc_R4         bits32:0x7FC00001", rendered);
        Assert.Contains("Ldfld          storeyField[1]", rendered);
        Assert.Contains("Ldsfld         vmStaticField[0]", rendered);
        Assert.Contains("Call           method#0 argc=2", rendered);
        Assert.Contains("CallExtern     extern#0 argc=1", rendered);
        Assert.Contains("Callvirtvirt   vtable[3] argc=4", rendered);
        Assert.Contains("Newanon        anonStorey#0", rendered);
        Assert.Contains("Ldtype         type#0", rendered);

        var roundTripped = PatchTextAssembly.Assemble(rendered, rebuilt, PatchTestData.Map());
        Assert.Equal(PatchWriter.WriteToBytes(rebuilt), PatchWriter.WriteToBytes(roundTripped));
    }

    [Fact]
    public void InternStringsSectionCanBeEditedAndAppendedInIlText()
    {
        var patch = PatchTestData.Patch();
        patch.InternStrings.Add("old-value");
        patch.Methods[0].Code =
        [
            PatchTestData.Op("StackSpace", 1),
            PatchTestData.Op("Ldstr", 0),
            PatchTestData.Op("Pop"),
            PatchTestData.Op("Ldc_I4", 42),
            PatchTestData.Op("Ret", 1),
        ];

        const string text = """
            .intern_strings 2
              #0 "updated-value\nline2"
              #1 "appended-value"
            .method #0
            StackSpace 1
            Ldstr 1
            Pop
            Ldc_I4 42
            Ret 1
            """;

        var rebuilt = PatchTextAssembly.Assemble(text, patch, PatchTestData.Map());
        Assert.Equal(["updated-value\nline2", "appended-value"], rebuilt.InternStrings);
        Assert.Equal(1, rebuilt.Methods[0].Code[1].Operand);

        // Truncating strings referenced by unmodified or edited methods is rejected by validation
        const string truncated = """
            .intern_strings 0
            .method #0
            StackSpace 1
            Ldstr 0
            Pop
            Ldc_I4 42
            Ret 1
            """;
        Assert.Throws<InvalidDataException>(() => PatchTextAssembly.Assemble(truncated, patch, PatchTestData.Map()));
    }
}
