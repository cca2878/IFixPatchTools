using System.Reflection;
using System.Security;
using System.Text;

namespace IFixPatch.Build;

/// <summary>
/// Emits a reusable MSBuild <c>IFixTarget.props</c> alongside a prepared target so standard C#
/// <c>.csproj</c> patch projects and component libraries compile against the exact same target
/// <c>compile-ref</c>, <c>DummyDll</c>, <c>net471</c> contract, and <c>IFixPatch.Annotations</c>
/// assembly as <see cref="SourceCompiler"/>, with deterministic Ordinal compile ordering,
/// declarative <c>&lt;IFixConstant&gt;</c> codegen, and full compile-input recording.
/// </summary>
public static class TargetPropsWriter
{
    public const string FileName = "IFixTarget.props";
    public const string AnnotationsAssemblyName = "IFixPatch.Annotations";
    private const string VersionMarker = "<!-- IFixTargetPropsVersion: 2 -->";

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
    /// Best-effort write during <see cref="AssemblyPreparer.Prepare(TargetProfile, string, string)"/>
    /// (skips silently if the target framework reference assembly pack is unavailable in the current environment).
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

    /// <summary>Ensures an up-to-date <c>IFixTarget.props</c> exists next to the prepared profile and returns its path.</summary>
    public static string Ensure(PreparedProfile prepared, string preparedProfilePath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(preparedProfilePath))!;
        var propsPath = string.IsNullOrWhiteSpace(prepared.TargetPropsPath)
            ? Path.Combine(dir, FileName)
            : Path.GetFullPath(prepared.TargetPropsPath);
        if (File.Exists(propsPath) && IsCurrentVersion(propsPath))
            return propsPath;
        return Write(prepared, Path.GetDirectoryName(propsPath)!);
    }

    private static bool IsCurrentVersion(string propsPath)
    {
        try
        {
            using var reader = new StreamReader(propsPath);
            return string.Equals(reader.ReadLine()?.Trim(), VersionMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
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
        sb.AppendLine(VersionMarker);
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
        sb.AppendLine("    <IFixDeterministicCompileOrder Condition=\"'$(IFixDeterministicCompileOrder)' == ''\">true</IFixDeterministicCompileOrder>");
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
        sb.Append(TargetsBlock);
        sb.AppendLine("</Project>");

        File.WriteAllText(propsPath, sb.ToString(), new UTF8Encoding(false));
        return propsPath;
    }

    private static string Escape(string value) => SecurityElement.Escape(value) ?? value;

    private const string TargetsBlock = """
          <UsingTask TaskName="_IFixGenerateConstantsTask"
                     TaskFactory="RoslynCodeTaskFactory"
                     AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
            <ParameterGroup>
              <Constants ParameterType="Microsoft.Build.Framework.ITaskItem[]" Required="true" />
              <OutputFile ParameterType="System.String" Required="true" />
            </ParameterGroup>
            <Task>
              <Using Namespace="System" />
              <Using Namespace="System.Collections.Generic" />
              <Using Namespace="System.IO" />
              <Using Namespace="System.Linq" />
              <Using Namespace="System.Text" />
              <Code Type="Fragment" Language="cs"><![CDATA[
                bool IsId(string s)
                {
                    if (string.IsNullOrEmpty(s)) return false;
                    if (!(char.IsLetter(s[0]) || s[0] == '_')) return false;
                    for (int i = 1; i < s.Length; i++)
                        if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_')) return false;
                    return true;
                }
                string EscapeLiteral(string s)
                {
                    var b = new StringBuilder(s.Length + 2);
                    b.Append('"');
                    foreach (var ch in s)
                    {
                        switch (ch)
                        {
                            case '\\': b.Append("\\\\"); break;
                            case '"': b.Append("\\\""); break;
                            case '\n': b.Append("\\n"); break;
                            case '\r': b.Append("\\r"); break;
                            case '\t': b.Append("\\t"); break;
                            case '\0': b.Append("\\0"); break;
                            default:
                                if (char.IsControl(ch)) b.Append("\\u").Append(((int)ch).ToString("X4"));
                                else b.Append(ch);
                                break;
                        }
                    }
                    b.Append('"');
                    return b.ToString();
                }

                var groups = new SortedDictionary<string, SortedDictionary<string, Tuple<string, string>>>(StringComparer.Ordinal);
                foreach (var item in Constants)
                {
                    var fullType = item.GetMetadata("Type");
                    var memberName = item.GetMetadata("Name");
                    if (string.IsNullOrWhiteSpace(fullType) || string.IsNullOrWhiteSpace(memberName))
                    {
                        var spec = item.ItemSpec ?? "";
                        var lastDot = spec.LastIndexOf('.');
                        if (lastDot <= 0 || lastDot >= spec.Length - 1)
                        {
                            Log.LogError("IFixConstant '{0}' must specify Namespace.Type.Member (or Type and Name metadata).", spec);
                            return false;
                        }
                        fullType = spec.Substring(0, lastDot);
                        memberName = spec.Substring(lastDot + 1);
                    }
                    var segments = fullType.Split('.');
                    if (segments.Any(seg => !IsId(seg)) || !IsId(memberName))
                    {
                        Log.LogError("Invalid IFixConstant identifier '{0}.{1}'.", fullType, memberName);
                        return false;
                    }
                    var acc = item.GetMetadata("Accessibility");
                    if (string.IsNullOrWhiteSpace(acc)) acc = "internal";
                    if (acc != "public" && acc != "internal" && acc != "private")
                    {
                        Log.LogError("Invalid IFixConstant Accessibility '{0}' (expected public, internal, or private).", acc);
                        return false;
                    }
                    var val = item.GetMetadata("Value") ?? "";
                    SortedDictionary<string, Tuple<string, string>> members;
                    if (!groups.TryGetValue(fullType, out members))
                    {
                        members = new SortedDictionary<string, Tuple<string, string>>(StringComparer.Ordinal);
                        groups[fullType] = members;
                    }
                    members[memberName] = Tuple.Create(acc, val);
                }

                var sb = new StringBuilder();
                sb.AppendLine("// Generated by IFixTarget.props from IFixConstant items.");
                foreach (var pair in groups)
                {
                    var segments = pair.Key.Split('.');
                    var className = segments[segments.Length - 1];
                    var ns = segments.Length > 1 ? string.Join(".", segments, 0, segments.Length - 1) : null;
                    if (ns != null) sb.Append("namespace ").Append(ns).AppendLine(" {");
                    sb.Append("public static partial class ").Append(className).AppendLine(" {");
                    foreach (var m in pair.Value)
                    {
                        sb.Append("    ").Append(m.Value.Item1).Append(" const string ")
                          .Append(m.Key).Append(" = ").Append(EscapeLiteral(m.Value.Item2)).AppendLine(";");
                    }
                    sb.AppendLine("}");
                    if (ns != null) sb.AppendLine("}");
                }

                var dir = Path.GetDirectoryName(Path.GetFullPath(OutputFile));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var rendered = sb.ToString();
                if (!File.Exists(OutputFile) || File.ReadAllText(OutputFile) != rendered)
                    File.WriteAllText(OutputFile, rendered, new UTF8Encoding(false));
              ]]></Code>
            </Task>
          </UsingTask>

          <UsingTask TaskName="_IFixSortCompileTask"
                     TaskFactory="RoslynCodeTaskFactory"
                     AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
            <ParameterGroup>
              <Items ParameterType="Microsoft.Build.Framework.ITaskItem[]" Required="true" />
              <ProjectDir ParameterType="System.String" Required="true" />
              <Sorted ParameterType="Microsoft.Build.Framework.ITaskItem[]" Output="true" />
            </ParameterGroup>
            <Task>
              <Using Namespace="System" />
              <Using Namespace="System.Collections.Generic" />
              <Using Namespace="System.IO" />
              <Using Namespace="System.Linq" />
              <Code Type="Fragment" Language="cs"><![CDATA[
                string RelativeSortKey(string baseDir, string fullPath)
                {
                    var normBase = Path.GetFullPath(baseDir).Replace('\\', '/').TrimEnd('/');
                    var normPath = Path.GetFullPath(fullPath).Replace('\\', '/');
                    var baseParts = normBase.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    var pathParts = normPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    int common = 0;
                    while (common < baseParts.Length && common < pathParts.Length &&
                           string.Equals(baseParts[common], pathParts[common], StringComparison.Ordinal))
                        common++;
                    var rel = new List<string>();
                    for (int i = common; i < baseParts.Length; i++) rel.Add("..");
                    for (int i = common; i < pathParts.Length; i++) rel.Add(pathParts[i]);
                    return string.Join("/", rel);
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                Sorted = Items
                    .Where(item => seen.Add(Path.GetFullPath(item.GetMetadata("FullPath"))))
                    .OrderBy(item => RelativeSortKey(ProjectDir, item.GetMetadata("FullPath")), StringComparer.Ordinal)
                    .ToArray();
              ]]></Code>
            </Task>
          </UsingTask>

          <Target Name="_IFixGenerateConstants"
                  BeforeTargets="BeforeCompile;CoreCompile"
                  Condition="'@(IFixConstant)' != ''">
            <PropertyGroup>
              <_IFixConstantsFile>$(IntermediateOutputPath)IFixConstants.g.cs</_IFixConstantsFile>
            </PropertyGroup>
            <_IFixGenerateConstantsTask Constants="@(IFixConstant)" OutputFile="$(_IFixConstantsFile)" />
            <ItemGroup>
              <Compile Remove="$(_IFixConstantsFile)" />
              <Compile Include="$(_IFixConstantsFile)" />
              <FileWrites Include="$(_IFixConstantsFile)" />
            </ItemGroup>
          </Target>

          <Target Name="_IFixSortCompileItems"
                  BeforeTargets="CoreCompile"
                  DependsOnTargets="_IFixGenerateConstants"
                  Condition="'$(IFixDeterministicCompileOrder)' == 'true' And '@(Compile)' != ''">
            <_IFixSortCompileTask Items="@(Compile)" ProjectDir="$(MSBuildProjectDirectory)">
              <Output TaskParameter="Sorted" ItemName="_IFixSortedCompile" />
            </_IFixSortCompileTask>
            <ItemGroup>
              <Compile Remove="@(Compile)" />
              <Compile Include="@(_IFixSortedCompile)" />
            </ItemGroup>
          </Target>

          <Target Name="_IFixRecordCompileInputs"
                  AfterTargets="CoreCompile"
                  Condition="'$(IFixCompileManifestDir)' != ''">
            <MakeDir Directories="$(IFixCompileManifestDir)" />
            <PropertyGroup>
              <_IFixFullIntermediateDir>$([System.IO.Path]::GetFullPath($([System.IO.Path]::Combine('$(MSBuildProjectDirectory)', '$(IntermediateOutputPath)'))))</_IFixFullIntermediateDir>
            </PropertyGroup>
            <WriteLinesToFile File="$(IFixCompileManifestDir)/$(MSBuildProjectName).inputs.txt"
                              Lines="PROJECT|$(MSBuildProjectFullPath);INTERMEDIATE|$(_IFixFullIntermediateDir);@(Compile->'COMPILE|%(FullPath)')"
                              Overwrite="true" />
          </Target>
        """;
}
