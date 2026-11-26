using System.Reflection;
using System.Security;
using System.Text;

namespace IFixPatch.Build;

/// <summary>
/// Emits a reusable MSBuild <c>IFixTarget.props</c> alongside a prepared target so standard C#
/// <c>.csproj</c> patch projects and component libraries compile against the exact same target
/// <c>compile-ref</c>, <c>DummyDll</c>, <c>net471</c> contract, and <c>IFixPatch.Annotations</c>
/// assembly as <see cref="SourceCompiler"/>.
/// </summary>
public static class TargetPropsWriter
{
    public const string FileName = "IFixTarget.props";
    public const string AnnotationsAssemblyName = "IFixPatch.Annotations";

    public static string? FindAnnotationsAssembly()
    {
        var fileName = AnnotationsAssemblyName + ".dll";
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine(Path.GetDirectoryName(typeof(TargetPropsWriter).Assembly.Location) ?? "", fileName),
        };
        foreach (var candidate in candidates)
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);

        // Fallback when running directly from a repo checkout before copy
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && current is not null; depth++, current = current.Parent)
        {
            foreach (var config in new[] { "Release", "Debug" })
            {
                var probe = Path.Combine(current.FullName, "IFixPatch.Annotations", "bin", config, "net471", fileName);
                if (File.Exists(probe))
                    return Path.GetFullPath(probe);
            }
        }
        return null;
    }

    /// <summary>
    /// Best-effort write during <see cref="AssemblyPreparer.Prepare"/> (skips silently if the target
    /// framework reference assembly pack is unavailable in the current environment).
    /// </summary>
    public static string? TryWrite(PreparedProfile prepared, string outputDirectory)
    {
        try
        {
            return Write(prepared, outputDirectory);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or NotSupportedException or FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Ensures <c>IFixTarget.props</c> exists next to the prepared profile and returns its path.</summary>
    public static string Ensure(PreparedProfile prepared, string preparedProfilePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(preparedProfilePath))!;
        var propsPath = string.IsNullOrWhiteSpace(prepared.TargetPropsPath)
            ? Path.Combine(dir, FileName)
            : Path.GetFullPath(prepared.TargetPropsPath);
        if (File.Exists(propsPath))
            return propsPath;
        return Write(prepared, dir);
    }

    public static string Write(PreparedProfile prepared, string outputDirectory)
    {
        outputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputDirectory);

        var frameworkDir = SourceCompiler.FindFrameworkReferenceDirectory(prepared.TargetFramework);
        var references = SourceCompiler.CollectReferences(prepared, includeAnnotations: false);

        string? stagedAnnotations = null;
        if (FindAnnotationsAssembly() is { } annotationsSource)
        {
            var annotationsDir = Path.Combine(outputDirectory, "annotations");
            Directory.CreateDirectory(annotationsDir);
            stagedAnnotations = Path.Combine(annotationsDir, AnnotationsAssemblyName + ".dll");
            File.Copy(annotationsSource, stagedAnnotations, overwrite: true);
        }

        var propsPath = Path.Combine(outputDirectory, FileName);
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <_IFixTargetPropsAlreadyImported>$(_IFixTargetPropsImported)</_IFixTargetPropsAlreadyImported>");
        sb.AppendLine("    <_IFixTargetPropsImported>true</_IFixTargetPropsImported>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <PropertyGroup Condition=\"'$(_IFixTargetPropsAlreadyImported)' != 'true'\">");
        sb.AppendLine($"    <TargetFramework Condition=\"'$(TargetFramework)' == ''\">{Escape(prepared.TargetFramework)}</TargetFramework>");
        sb.AppendLine($"    <FrameworkPathOverride Condition=\"'$(FrameworkPathOverride)' == ''\">{Escape(frameworkDir)}</FrameworkPathOverride>");
        sb.AppendLine("    <LangVersion Condition=\"'$(LangVersion)' == ''\">latest</LangVersion>");
        sb.AppendLine("    <NoStdLib>true</NoStdLib>");
        sb.AppendLine("    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>");
        sb.AppendLine("    <AddAdditionalExplicitAssemblyReferences>false</AddAdditionalExplicitAssemblyReferences>");
        sb.AppendLine("    <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>");
        sb.AppendLine("    <DebugType Condition=\"'$(DebugType)' == ''\">portable</DebugType>");
        sb.AppendLine("    <Optimize Condition=\"'$(Optimize)' == ''\">true</Optimize>");
        sb.AppendLine("    <Deterministic>true</Deterministic>");
        sb.AppendLine("    <IFixTargetPreparedProfile>$(MSBuildThisFileDirectory)prepared-profile.json</IFixTargetPreparedProfile>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup Condition=\"'$(_IFixTargetPropsAlreadyImported)' != 'true'\">");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AppendReference(string dllPath)
        {
            var asmName = AssemblyName.GetAssemblyName(dllPath).Name
                ?? Path.GetFileNameWithoutExtension(dllPath);
            if (!seenNames.Add(asmName))
                return;
            sb.AppendLine($"    <Reference Include=\"{Escape(asmName)}\">");
            sb.AppendLine($"      <HintPath>{Escape(Path.GetFullPath(dllPath))}</HintPath>");
            sb.AppendLine("      <Private>false</Private>");
            sb.AppendLine("    </Reference>");
        }

        foreach (var reference in references)
            AppendReference(reference);
        if (stagedAnnotations is not null)
            AppendReference(stagedAnnotations);

        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");

        File.WriteAllText(propsPath, sb.ToString(), new UTF8Encoding(false));
        return propsPath;
    }

    private static string Escape(string value) => SecurityElement.Escape(value) ?? value;
}
