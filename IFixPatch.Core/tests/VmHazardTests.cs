namespace IFixPatch.Core.Tests;

public sealed class VmHazardTests
{
    [Fact]
    public void FlagsFinallyTryRegionInsideAnotherFinallyHandler()
    {
        var patch = new PatchFile
        {
            FullyParsed = true,
            Methods =
            [
                new IFixMethod
                {
                    Id = 0,
                    Code = Enumerable.Repeat(new Instr { Code = 1, Operand = 0 }, 16).ToList(),
                    Handlers =
                    [
                        new Eh { HandlerType = 2, TryStart = 1, TryEnd = 4, HandlerStart = 4, HandlerEnd = 14 },
                        new Eh { HandlerType = 2, TryStart = 5, TryEnd = 8, HandlerStart = 8, HandlerEnd = 12 },
                    ],
                }
            ],
        };

        var hazard = Assert.Single(PatchHazardCheck.Check(patch));
        Assert.Equal("nested-finally", hazard.Rule);
        Assert.Equal(0, hazard.MethodId);
        Assert.Equal(0, hazard.OuterHandlerIndex);
        Assert.Equal(1, hazard.InnerHandlerIndex);
    }

    [Fact]
    public void AllowsNestedFinallyInsideOuterTryRegion()
    {
        var patch = new PatchFile
        {
            FullyParsed = true,
            Methods =
            [
                new IFixMethod
                {
                    Id = 0,
                    Code = Enumerable.Repeat(new Instr { Code = 1, Operand = 0 }, 16).ToList(),
                    Handlers =
                    [
                        new Eh { HandlerType = 2, TryStart = 1, TryEnd = 10, HandlerStart = 10, HandlerEnd = 14 },
                        new Eh { HandlerType = 2, TryStart = 2, TryEnd = 5, HandlerStart = 5, HandlerEnd = 8 },
                    ],
                }
            ],
        };

        Assert.Empty(PatchHazardCheck.Check(patch));
    }

    [Fact]
    public void HandlesOpenEndedOuterFinallyHandlerAndFlagsFilterOrFaultHandlers()
    {
        var patch = new PatchFile
        {
            FullyParsed = true,
            Methods =
            [
                new IFixMethod
                {
                    Id = 0,
                    Code = Enumerable.Repeat(new Instr { Code = 1, Operand = 0 }, 12).ToList(),
                    Handlers =
                    [
                        new Eh { HandlerType = 2, TryStart = 1, TryEnd = 3, HandlerStart = 3, HandlerEnd = -1 },
                        new Eh { HandlerType = 2, TryStart = 4, TryEnd = 6, HandlerStart = 6, HandlerEnd = 9 },
                        new Eh { HandlerType = 1, TryStart = 1, TryEnd = 2, HandlerStart = 2, HandlerEnd = 3 },
                        new Eh { HandlerType = 4, TryStart = 1, TryEnd = 2, HandlerStart = 2, HandlerEnd = 3 },
                    ],
                }
            ],
        };

        var hazards = PatchHazardCheck.Check(patch);
        Assert.Contains(hazards, h => h.Rule == "nested-finally");
        Assert.Equal(2, hazards.Count(h => h.Rule == "unsupported-eh-kind"));
    }

    [Fact]
    public void FlagsOpcodesUnhandledByUpstreamVirtualMachine()
    {
        var map = OpCodeMap.FromPairs([(1, "StackSpace"), (2, "Localloc"), (3, "Sub_Ovf"), (4, "Ret")]);
        var patch = new PatchFile
        {
            Methods =
            [
                new IFixMethod
                {
                    Id = 0,
                    Code =
                    [
                        new Instr { Code = 1, Operand = 2 },
                        new Instr { Code = 2, Operand = 0 },
                        new Instr { Code = 3, Operand = 0 },
                        new Instr { Code = 4, Operand = 0 },
                    ],
                },
            ],
        };

        var hazards = PatchHazardCheck.Check(patch, map);
        Assert.Contains(hazards, h => h.Rule == "unsupported-vm-opcode" && h.Message.Contains("Localloc"));
        Assert.Contains(hazards, h => h.Rule == "unsupported-vm-opcode" && h.Message.Contains("Sub_Ovf"));
    }
}
