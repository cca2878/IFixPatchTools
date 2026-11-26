using System.Text;
using System.Text.Json;
using Mono.Cecil;

namespace IFixPatch.Build;

public sealed class TargetInspectQuery
{
    public string? MethodsPattern { get; set; }
    public string? FieldsPattern { get; set; }
    public bool IncludeBridges { get; set; }
    public bool IncludeWrappers { get; set; }
    public int Limit { get; set; } = 50;
}

public sealed record TargetMethodMatch(string Signature, int? IdTag, int? NativeSlot);

public sealed record TargetFieldMatch(
    string DeclaringType,
    string Name,
    string FieldType,
    string Visibility,
    bool IsStatic,
    bool IsInitOnly,
    bool IsLiteral,
    bool IsBackingField,
    string? BackedProperty);

public sealed class TargetSummary
{
    public string Profile { get; set; } = "";
    public string TargetAssembly { get; set; } = "";
    public int Methods { get; set; }
    public int IdMapSlots { get; set; }
    public int FieldTypes { get; set; }
    public int Fields { get; set; }
    public int BridgeInterfaces { get; set; }
    public int DynamicWrappers { get; set; }
    public string? KnownPatchMagic { get; set; }
}

public sealed class TargetInspectResult
{
    public TargetSummary Summary { get; set; } = new();
    public List<TargetMethodMatch>? Methods { get; set; }
    public List<TargetFieldMatch>? Fields { get; set; }
    public List<string>? BridgeInterfaces { get; set; }
    public List<DynamicWrapperSignature>? DynamicWrappers { get; set; }
    public int Limit { get; set; }
}

public sealed class ScaffoldOptions
{
    public string TargetSignature { get; set; } = "";
    public string Namespace { get; set; } = "Patch";
    public string ClassName { get; set; } = "PatchImpl";
    public string? MethodName { get; set; }
}

public sealed class ScaffoldResult
{
    public string TargetSignature { get; set; } = "";
    public int NativeSlot { get; set; }
    public string ImplementationSignature { get; set; } = "";
    public string CSharpCode { get; set; } = "";
    public string BindingJson { get; set; } = "";
}

public static class TargetInspector
{
    public static TargetInspectResult Inspect(PreparedProfile prepared, TargetInspectQuery? query = null)
    {
        query ??= new TargetInspectQuery();
        if (query.Limit <= 0)
            throw new ArgumentException("Limit must be positive.", nameof(query));

        BuildPipeline.ValidatePrepared(prepared);
        var layout = InjectionLayout.Load(prepared);
        var catalog = SourceBuilderJson.Load<AssemblyCatalog>(prepared.CatalogPath);
        var fieldCatalog = SourceBuilderJson.Load<FieldCatalog>(prepared.FieldCatalogPath);
        var (bridges, wrappers) = LoadContracts(prepared, layout);

        var result = new TargetInspectResult
        {
            Limit = query.Limit,
            Summary = new TargetSummary
            {
                Profile = prepared.Name,
                TargetAssembly = prepared.TargetAssemblyIdentity,
                Methods = catalog.Methods.Count,
                IdMapSlots = catalog.IdMap.Count,
                FieldTypes = fieldCatalog.Types.Count,
                Fields = fieldCatalog.Types.Sum(t => t.Fields.Count),
                BridgeInterfaces = bridges.Count,
                DynamicWrappers = wrappers.Count,
                KnownPatchMagic = prepared.KnownPatchMagic is { } m ? $"0x{m:X16}" : null,
            },
        };

        if (query.MethodsPattern is not null)
        {
            var idMap = catalog.IdMap.ToDictionary(entry => entry.Field, entry => entry.Slot, StringComparer.Ordinal);
            result.Methods = catalog.Methods
                .Where(m => query.MethodsPattern.Length == 0 || m.Signature.Contains(query.MethodsPattern, StringComparison.OrdinalIgnoreCase))
                .Take(query.Limit)
                .Select(m => new TargetMethodMatch(m.Signature, m.IdTag, TryResolveSlot(m, idMap)))
                .ToList();
        }

        if (query.FieldsPattern is not null)
        {
            result.Fields = fieldCatalog.Types
                .SelectMany(t => t.Fields.Select(f => (Type: t.Type, Field: f)))
                .Where(item => query.FieldsPattern.Length == 0 ||
                    item.Type.Contains(query.FieldsPattern, StringComparison.OrdinalIgnoreCase) ||
                    item.Field.Name.Contains(query.FieldsPattern, StringComparison.OrdinalIgnoreCase) ||
                    $"{item.Type}::{item.Field.Name}".Contains(query.FieldsPattern, StringComparison.OrdinalIgnoreCase))
                .Take(query.Limit)
                .Select(item => new TargetFieldMatch(
                    item.Type,
                    item.Field.Name,
                    item.Field.FieldType,
                    item.Field.Visibility,
                    item.Field.IsStatic,
                    item.Field.IsInitOnly,
                    item.Field.IsLiteral,
                    item.Field.IsBackingField,
                    item.Field.BackedProperty))
                .ToList();
        }

        if (query.IncludeBridges)
            result.BridgeInterfaces = bridges;
        if (query.IncludeWrappers)
            result.DynamicWrappers = wrappers;

        return result;
    }

    public static ScaffoldResult Scaffold(PreparedProfile prepared, ScaffoldOptions options)
    {
        BuildPipeline.ValidatePrepared(prepared);
        var catalog = SourceBuilderJson.Load<AssemblyCatalog>(prepared.CatalogPath);
        var idMap = catalog.IdMap.ToDictionary(entry => entry.Field, entry => entry.Slot, StringComparer.Ordinal);

        using var clean = AssemblyDefinition.ReadAssembly(prepared.CleanAssemblyPath, new ReaderParameters { InMemory = true });
        var target = FindMethod(clean.MainModule, options.TargetSignature);
        if (target.HasGenericParameters || target.DeclaringType.HasGenericParameters)
            throw new NotSupportedException("Generic target methods are not supported for replacement patches: " + target.FullName);

        var idTag = ReadIdTag(target) ?? 0;
        var idMapField = target.DeclaringType.FullName.Replace('.', '-').Replace('/', '-') + "-" + target.Name + idTag;
        if (!idMap.TryGetValue(idMapField, out var slot))
            throw new InvalidDataException($"Target method has no native IFix IDMAP slot ({idMapField}): {target.FullName}");

        var implMethodName = string.IsNullOrWhiteSpace(options.MethodName) ? SanitizeIdentifier(target.Name) : options.MethodName;
        var parameters = new List<string>();
        var cecilParameters = new List<string>();

        if (target.HasThis)
        {
            var selfCSharp = FormatCSharpType(target.DeclaringType);
            var selfCecil = target.DeclaringType.IsValueType
                ? target.DeclaringType.FullName + "&"
                : target.DeclaringType.FullName;
            parameters.Add(target.DeclaringType.IsValueType ? $"ref {selfCSharp} self" : $"{selfCSharp} self");
            cecilParameters.Add(selfCecil);
        }

        for (var i = 0; i < target.Parameters.Count; i++)
        {
            var param = target.Parameters[i];
            var name = string.IsNullOrWhiteSpace(param.Name) ? $"arg{i}" : param.Name;
            var modifier = param.IsOut ? "out " : param.IsIn ? "in " : param.ParameterType is ByReferenceType ? "ref " : "";
            var displayType = param.ParameterType is ByReferenceType byRef ? byRef.ElementType : param.ParameterType;
            parameters.Add($"{modifier}{FormatCSharpType(displayType)} {EscapeIdentifier(name)}");
            cecilParameters.Add(param.ParameterType.FullName);
        }

        var returnCSharp = FormatCSharpType(target.ReturnType);
        var implSignature = $"{target.ReturnType.FullName} {options.Namespace}.{options.ClassName}::{implMethodName}({string.Join(",", cecilParameters)})";
        var bindingJson = JsonSerializer.Serialize(new { target = target.FullName, implementation = implSignature }, SourceBuilderJson.Options);

        var stub = new StringBuilder();
        stub.AppendLine($"// Target: {target.FullName} (IDMAP slot {slot})");
        stub.AppendLine($"namespace {options.Namespace}");
        stub.AppendLine("{");
        stub.AppendLine($"    public static partial class {options.ClassName}");
        stub.AppendLine("    {");
        stub.AppendLine($"        public static {returnCSharp} {implMethodName}({string.Join(", ", parameters)})");
        stub.AppendLine("        {");
        stub.AppendLine("            throw new System.NotImplementedException();");
        stub.AppendLine("        }");
        stub.AppendLine("    }");
        stub.AppendLine("}");
        stub.AppendLine();
        stub.AppendLine("// patch.json binding:");
        stub.AppendLine(bindingJson);

        return new ScaffoldResult
        {
            TargetSignature = target.FullName,
            NativeSlot = slot,
            ImplementationSignature = implSignature,
            CSharpCode = stub.ToString(),
            BindingJson = bindingJson,
        };
    }

    private static (List<string> Bridges, List<DynamicWrapperSignature> Wrappers) LoadContracts(
        PreparedProfile prepared, InjectionLayout layout)
    {
        if (layout.BridgeInterfaces is not null && layout.DynamicWrappers is not null)
            return (layout.BridgeInterfaces, layout.DynamicWrappers);

        using var original = AssemblyDefinition.ReadAssembly(prepared.SourceAssemblyPath, new ReaderParameters { InMemory = true });
        var bridge = original.MainModule.GetTypes().Single(t => t.FullName == layout.InterfaceBridgeType);
        var bridges = bridge.Interfaces.Select(i => i.InterfaceType.FullName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var wrapper = original.MainModule.GetTypes().Single(t => t.FullName == layout.DynamicWrapperType);
        var wrappers = wrapper.Methods
            .Where(m => m.Name.StartsWith("__Gen_Wrap_", StringComparison.Ordinal))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => new DynamicWrapperSignature
            {
                Name = m.Name,
                ReturnType = m.ReturnType.FullName,
                Parameters = m.Parameters.Select(p => new WrapperParameter { Type = p.ParameterType.FullName, IsIn = p.IsIn, IsOut = p.IsOut }).ToList(),
            }).ToList();
        return (bridges, wrappers);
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

    private static MethodDefinition FindMethod(ModuleDefinition module, string fullName)
    {
        var matches = module.AllTypes().SelectMany(t => t.Methods).Where(m => m.FullName == fullName).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidDataException($"Method not found: {fullName}"),
            _ => throw new InvalidDataException($"Method is ambiguous: {fullName}"),
        };
    }

    private static int? ReadIdTag(MethodDefinition method)
    {
        var attr = method.CustomAttributes.FirstOrDefault(a =>
            a.AttributeType.FullName is "IFix.Core.IDTagAttribute" or "IFix.IDTagAttribute");
        if (attr is null || attr.ConstructorArguments.Count != 1) return null;
        return Convert.ToInt32(attr.ConstructorArguments[0].Value);
    }

    private static string FormatCSharpType(TypeReference type) => type switch
    {
        ByReferenceType byRef => FormatCSharpType(byRef.ElementType),
        PointerType pointer => FormatCSharpType(pointer.ElementType) + "*",
        ArrayType array => FormatCSharpType(array.ElementType) + (array.IsVector ? "[]" : "[" + new string(',', array.Rank - 1) + "]"),
        GenericInstanceType generic => StripArity(generic.ElementType.FullName).Replace('/', '.') +
            "<" + string.Join(", ", generic.GenericArguments.Select(FormatCSharpType)) + ">",
        _ => type.FullName switch
        {
            "System.Void" => "void",
            "System.Object" => "object",
            "System.String" => "string",
            "System.Boolean" => "bool",
            "System.SByte" => "sbyte",
            "System.Byte" => "byte",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Char" => "char",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Decimal" => "decimal",
            _ => type.FullName.Replace('/', '.'),
        }
    };

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string SanitizeIdentifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        if (sb.Length == 0 || char.IsDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }

    private static string EscapeIdentifier(string name) =>
        ReservedKeywords.Contains(name) ? "@" + name : name;

    private static readonly HashSet<string> ReservedKeywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while",
    ];
}
