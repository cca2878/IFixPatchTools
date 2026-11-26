using IFixPatch.Decompile.Tests;
using System.Reflection;
using System.Text.Json;
using IFixPatch.Core;

namespace IFixPatch.Cli.Tests;

public sealed class PatchDiffCommandTests
{
    [Fact]
    public async Task DiffCommandReportsTextAndJsonDifferencesBetweenTwoPatches()
    {
        using var f = new DecompilerFixture();
        var mapPath = Path.Combine(f.DirectoryPath, "opcodes.txt");
        f.SaveMap(mapPath);

        var left = f.Patch();
        left.InternStrings.Add("v1");
        f.Method(left, f.Op("StackSpace", 1), f.Op("Ldc_I4", 10), f.Op("Ret", 1));
        f.Fix(left, 0, "ReadA");

        var right = f.Patch();
        right.InternStrings.Add("v2");
        f.Method(right, f.Op("StackSpace", 1), f.Op("Ldc_I4", 42), f.Op("Ret", 1));
        f.Fix(right, 0, "ReadA");

        var leftPath = Path.Combine(f.DirectoryPath, "left.bytes");
        var rightPath = Path.Combine(f.DirectoryPath, "right.bytes");
        PatchWriter.WriteFile(leftPath, left);
        PatchWriter.WriteFile(rightPath, right);

        var text = await Invoke("diff", leftPath, rightPath, "--opcode-map", mapPath);
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("IFix 补丁对比", text.Output);
        Assert.Contains("~ fix:", text.Output);

        var json = await Invoke("diff", leftPath, rightPath, "--opcode-map", mapPath, "--json");
        Assert.Equal(0, json.ExitCode);
        using var doc = JsonDocument.Parse(json.Output);
        Assert.True(doc.RootElement.GetProperty("hasDifferences").GetBoolean());
        Assert.Single(doc.RootElement.GetProperty("changedFixes").EnumerateArray());
        Assert.Equal("v2", Assert.Single(doc.RootElement.GetProperty("addedStrings").EnumerateArray()).GetString());
        Assert.Equal("v1", Assert.Single(doc.RootElement.GetProperty("removedStrings").EnumerateArray()).GetString());
    }

    private static async Task<(int ExitCode, string Output, string Error)> Invoke(params string[] args)
    {
        var r = await CliTestHelper.Invoke(["patch", ..args]);
        return (r.ExitCode, r.Output, r.Error);
    }
}
