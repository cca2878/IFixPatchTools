namespace IFixPatch.Build.Tests;

public sealed class ManifestTests
{
    [Fact]
    public void ResolvesSourcesRelativeToTheirManifestWithStableDeduplication()
    {
        using var directory = new ManifestDirectoryFixture();
        File.WriteAllText(Path.Combine(directory.DirectoryPath, "B.cs"), "// B");
        File.WriteAllText(Path.Combine(directory.DirectoryPath, "A.cs"), "// A");
        Directory.CreateDirectory(Path.Combine(directory.DirectoryPath, "nested"));
        File.WriteAllText(Path.Combine(directory.DirectoryPath, "nested", "C.cs"), "// C");
        var result = PathAndHash.ResolveSources(Path.Combine(directory.DirectoryPath, "patch.json"), ["B.cs", "*.cs", "**/*.cs"]);
        Assert.Equal(new[] { "B.cs", "A.cs", Path.Combine("nested", "C.cs") }, result.Select(path => Path.GetRelativePath(directory.DirectoryPath, path)));
    }

    [Fact]
    public void RejectsUnmatchedSourcePatternsInsteadOfBuildingAnEmptyPatch()
    {
        using var directory = new ManifestDirectoryFixture();
        Assert.Contains("matched no files", Assert.Throws<InvalidDataException>(() =>
            PathAndHash.ResolveSources(Path.Combine(directory.DirectoryPath, "patch.json"), ["*.cs"])).Message);
    }

    [Theory]
    [InlineData("*/Patch.cs")]
    [InlineData("**/nested/Patch.cs")]
    public void RejectsDirectoryPatternsWhoseExpansionIsUnsupported(string pattern)
    {
        using var directory = new ManifestDirectoryFixture();
        Assert.Throws<NotSupportedException>(() => PathAndHash.ResolveSources(Path.Combine(directory.DirectoryPath, "patch.json"), [pattern]));
    }

    [Fact]
    public void ResolvesRootedAbsoluteWildcardPatternsAndExclusionsWithoutRebasingToManifestDir()
    {
        using var manifestDir = new ManifestDirectoryFixture();
        using var externalDir = new ManifestDirectoryFixture();
        var srcDir = Directory.CreateDirectory(Path.Combine(externalDir.DirectoryPath, "src")).FullName;
        var nestedDir = Directory.CreateDirectory(Path.Combine(srcDir, "sub")).FullName;
        var aPath = Path.Combine(srcDir, "A.cs");
        var skipPath = Path.Combine(srcDir, "SkipMe.cs");
        var subPath = Path.Combine(nestedDir, "B.cs");
        File.WriteAllText(aPath, "// A");
        File.WriteAllText(skipPath, "// Skip");
        File.WriteAllText(subPath, "// B");

        var manifestPath = Path.Combine(manifestDir.DirectoryPath, "patch.json");
        var flatPattern = Path.Combine(srcDir, "*.cs");
        var recursivePattern = Path.Combine(srcDir, "**", "*.cs");
        var excludePattern = Path.Combine(srcDir, "Skip*.cs");

        var flat = PathAndHash.ResolveSources(manifestPath, [flatPattern], [excludePattern]);
        Assert.Equal([Path.GetFullPath(aPath)], flat);

        var recursive = PathAndHash.ResolveSources(manifestPath, [recursivePattern], [excludePattern]);
        Assert.Equal([Path.GetFullPath(aPath), Path.GetFullPath(subPath)], recursive);
    }

    private sealed class ManifestDirectoryFixture : IDisposable
    {
        public string DirectoryPath { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ifix-manifest-unit-" + Guid.NewGuid().ToString("N"));
        public ManifestDirectoryFixture() => Directory.CreateDirectory(DirectoryPath);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
