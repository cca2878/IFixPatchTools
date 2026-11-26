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
        Assert.Contains("; fix: Example.Calculator::Value()", rendered);
        Assert.Contains("Ldc_I8         -9223372036854775808", rendered);
        Assert.Contains("Ldc_R8               -1.5", rendered);
        Assert.Contains("Switch         [L0012, L0013]", rendered);
        Assert.Contains("Br                  L0013", rendered);

        // Strip every comment and verify it still round-trips byte-identically!
        var commentFree = string.Join('\n', rendered.Split('\n').Select(line =>
        {
            if (line.TrimStart().StartsWith(';')) return "";
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith(".meta ", StringComparison.Ordinal) ||
                trimmed.StartsWith(".extern_types ", StringComparison.Ordinal) ||
                trimmed.StartsWith(".intern_strings ", StringComparison.Ordinal) ||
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
            IncludeHeader = false,
        });
        Assert.DoesNotContain(".meta ", partial);
        Assert.DoesNotContain(".method #0", partial);
        Assert.Contains("; fix: Example.Calculator::Second()", partial);
        Assert.Contains(".method #1", partial);

        var edited = partial.Replace("99", "123");
        var rebuilt = PatchTextAssembly.Assemble(edited, patch, PatchTestData.Map());
        Assert.Equal(42, rebuilt.Methods[0].Code[1].Operand);
        Assert.Equal(123, rebuilt.Methods[1].Code[1].Operand);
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
