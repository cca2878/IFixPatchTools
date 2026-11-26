using System.Text.RegularExpressions;
using Mono.Cecil;
using TypeName = System.Reflection.Metadata.TypeName;

namespace IFixPatch.Core;

public sealed record MetadataAuditIssue(string Section, int Index, string Signature, string Reason);

public sealed record ReturnTypeAmbiguity(
    string Section,
    int Index,
    string Signature,
    string Reason,
    string[] Candidates);

public sealed class PatchMetadataAuditReport
{
    public int Types { get; set; }
    public int ExternMethods { get; set; }
    public int Fixes { get; set; }
    public int Fields { get; set; }
    public List<MetadataAuditIssue> Errors { get; set; } = [];
    public List<ReturnTypeAmbiguity> ReturnTypeAmbiguities { get; set; } = [];
    public bool IsClean => Errors.Count == 0;
}

/// <summary>
/// Audits exact Native loader metadata prerequisites against a DummyDll metadata set:
/// strict assembly-owned extern types, DeclaredOnly exact-parameter methods (with return-type
/// ambiguity diagnostics), and fields visible under Native binding flags.
/// </summary>
public static partial class PatchMetadataAudit
{
    [GeneratedRegex(@"!!(\d+)")]
    private static partial Regex MethodGenericParamToken();

    public static PatchMetadataAuditReport Audit(PatchFile patch, DummyDllSource metadata)
    {
        var report = new PatchMetadataAuditReport
        {
            Types = patch.ExternTypes.Count,
            ExternMethods = patch.ExternMethods.Count,
            Fixes = patch.FixList.Count,
            Fields = patch.Fields.Count,
        };

        if (!patch.FullyParsed)
        {
            report.Errors.Add(new("patch", -1, "", "patch was not fully parsed: " + patch.ParseNote));
            return report;
        }
        if (patch.TrailingBytes != 0)
        {
            report.Errors.Add(new("patch", -1, "", $"patch has {patch.TrailingBytes} trailing bytes"));
            return report;
        }

        using var module = ModuleDefinition.CreateModule("MetadataAudit", new ModuleParameters
        {
            Kind = ModuleKind.Dll,
            AssemblyResolver = metadata.Resolver,
        });
        var resolver = new AqnResolver(metadata, module);
        var refs = new TypeReference?[patch.ExternTypes.Count];

        for (var i = 0; i < patch.ExternTypes.Count; i++)
        {
            var aqn = patch.ExternTypes[i];
            var resolved = resolver.Resolve(aqn);
            refs[i] = resolved;
            if (!VerifyTypeOwnership(aqn, resolved, out var reason))
                report.Errors.Add(new("type", i, aqn, reason));
        }

        for (var i = 0; i < patch.ExternMethods.Count; i++)
            AuditMethod("extern-method", i, patch.ExternMethods[i], refs, report);
        for (var i = 0; i < patch.FixList.Count; i++)
            AuditMethod("fix-method", i, patch.FixList[i].Method, refs, report);
        for (var i = 0; i < patch.Fields.Count; i++)
            AuditField(i, patch.Fields[i], refs, report);

        return report;
    }

    private static bool VerifyTypeOwnership(string aqn, TypeReference? resolved, out string reason)
    {
        if (resolved is null)
        {
            reason = "type definition absent from target metadata";
            return false;
        }
        TypeName parsed;
        try { parsed = TypeName.Parse(aqn); }
        catch (Exception error)
        {
            reason = "malformed assembly-qualified type name: " + error.Message;
            return false;
        }
        return VerifyNode(parsed, resolved, out reason);
    }

    private static bool VerifyNode(TypeName expected, TypeReference actual, out string reason)
    {
        if (expected.IsArray)
        {
            if (actual is not ArrayType array)
            {
                reason = "expected array type";
                return false;
            }
            return VerifyNode(expected.GetElementType(), array.ElementType, out reason);
        }
        if (expected.IsByRef)
        {
            if (actual is not ByReferenceType byRef)
            {
                reason = "expected byref type";
                return false;
            }
            return VerifyNode(expected.GetElementType(), byRef.ElementType, out reason);
        }
        if (expected.IsPointer)
        {
            if (actual is not PointerType pointer)
            {
                reason = "expected pointer type";
                return false;
            }
            return VerifyNode(expected.GetElementType(), pointer.ElementType, out reason);
        }
        if (expected.IsConstructedGenericType)
        {
            if (actual is not GenericInstanceType generic)
            {
                reason = "expected constructed generic type";
                return false;
            }
            if (!VerifyNode(expected.GetGenericTypeDefinition(), generic.ElementType, out reason))
                return false;
            var expectedArgs = expected.GetGenericArguments();
            if (expectedArgs.Length != generic.GenericArguments.Count)
            {
                reason = "generic argument count mismatch";
                return false;
            }
            for (var i = 0; i < expectedArgs.Length; i++)
                if (!VerifyNode(expectedArgs[i], generic.GenericArguments[i], out reason))
                    return false;
            reason = "";
            return true;
        }

        var definition = actual.GetElementType().Resolve();
        if (definition is null)
        {
            reason = "type definition absent from named target assembly";
            return false;
        }
        if (expected.AssemblyName?.Name is { Length: > 0 } expectedAssembly &&
            !StringComparer.OrdinalIgnoreCase.Equals(definition.Module.Assembly.Name.Name, expectedAssembly))
        {
            reason = $"type definition resolved in {definition.Module.Assembly.Name.Name} instead of named target assembly {expectedAssembly}";
            return false;
        }
        reason = "";
        return true;
    }

    private static void AuditMethod(
        string section,
        int index,
        ExternMethodSig signature,
        TypeReference?[] refs,
        PatchMetadataAuditReport report)
    {
        var description = DescribeMethod(signature, refs);
        if (signature.DeclaringTypeId < 0 || signature.DeclaringTypeId >= refs.Length)
        {
            report.Errors.Add(new(section, index, description, $"declaring type index {signature.DeclaringTypeId} out of range"));
            return;
        }

        var owner = refs[signature.DeclaringTypeId];
        var type = owner?.GetElementType().Resolve();
        if (owner is null || type is null)
        {
            report.Errors.Add(new(section, index, description, "declaring type could not be resolved"));
            return;
        }

        var matches = new List<MethodDefinition>();
        foreach (var candidate in type.Methods)
        {
            if (candidate.Name != signature.Name || candidate.Parameters.Count != signature.Params.Count)
                continue;
            if (signature.IsGenericInstance
                ? candidate.GenericParameters.Count != signature.GenericArgTypeIds.Count
                : candidate.HasGenericParameters)
                continue;

            var matched = true;
            for (var j = 0; j < signature.Params.Count && matched; j++)
            {
                var param = signature.Params[j];
                var actual = Bind(candidate.Parameters[j].ParameterType, owner);
                if (param.IsGeneric)
                {
                    if (string.IsNullOrWhiteSpace(param.GenericName))
                    {
                        matched = false;
                        break;
                    }
                    var outOfRange = false;
                    var expected = MethodGenericParamToken().Replace(param.GenericName, match =>
                    {
                        var pos = int.Parse(match.Groups[1].Value);
                        if (pos < 0 || pos >= candidate.GenericParameters.Count)
                        {
                            outOfRange = true;
                            return match.Value;
                        }
                        return candidate.GenericParameters[pos].Name;
                    });
                    matched = !outOfRange && expected == ReflectionName(actual);
                }
                else
                {
                    if (param.TypeId < 0 || param.TypeId >= refs.Length || refs[param.TypeId] is null)
                    {
                        matched = false;
                        break;
                    }
                    matched = TypeIdentity(actual) == TypeIdentity(refs[param.TypeId]!);
                }
            }
            if (matched)
                matches.Add(candidate);
        }

        if (matches.Count == 0)
        {
            report.Errors.Add(new(section, index, description, "no exact declared method"));
            return;
        }

        if (matches.Select(m => TypeIdentity(Bind(m.ReturnType, owner))).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            report.ReturnTypeAmbiguities.Add(new(
                section,
                index,
                description,
                "IFix method key excludes return type; runtime reflection order determines binding",
                matches.Select(m => m.FullName).ToArray()));
        }
    }

    private static void AuditField(
        int index,
        FieldEntry field,
        TypeReference?[] refs,
        PatchMetadataAuditReport report)
    {
        if (field.IsNew) return;
        var declaring = field.DeclaringTypeId >= 0 && field.DeclaringTypeId < refs.Length
            ? TypeIdentity(refs[field.DeclaringTypeId])
            : $"<type#{field.DeclaringTypeId}>";
        var signature = declaring + "::" + field.Name;

        if (field.DeclaringTypeId < 0 || field.DeclaringTypeId >= refs.Length)
        {
            report.Errors.Add(new("field", index, signature, $"declaring type index {field.DeclaringTypeId} out of range"));
            return;
        }

        var type = refs[field.DeclaringTypeId]?.GetElementType().Resolve();
        FieldDefinition? found = null;
        var inherited = false;
        while (type is not null)
        {
            found = type.Fields.FirstOrDefault(candidate =>
                candidate.Name == field.Name && (!inherited || (!candidate.IsPrivate && !candidate.IsStatic)));
            if (found is not null) break;
            inherited = true;
            type = type.BaseType?.Resolve();
        }
        if (found is null)
            report.Errors.Add(new("field", index, signature, "field absent under Native binding flags"));
    }

    private static TypeReference Bind(TypeReference type, TypeReference owner)
    {
        if (type is GenericParameter gp && gp.Type == GenericParameterType.Type && owner is GenericInstanceType gi && gp.Position < gi.GenericArguments.Count)
            return gi.GenericArguments[gp.Position];
        if (type is ByReferenceType byRef) return new ByReferenceType(Bind(byRef.ElementType, owner));
        if (type is ArrayType array)
            return array.IsVector ? new ArrayType(Bind(array.ElementType, owner)) : new ArrayType(Bind(array.ElementType, owner), array.Rank);
        if (type is PointerType pointer) return new PointerType(Bind(pointer.ElementType, owner));
        if (type is GenericInstanceType instance)
        {
            var bound = new GenericInstanceType(instance.ElementType);
            foreach (var argument in instance.GenericArguments)
                bound.GenericArguments.Add(Bind(argument, owner));
            return bound;
        }
        return type;
    }

    private static string ReflectionName(TypeReference type) => type switch
    {
        GenericInstanceType gi => gi.ElementType.FullName.Replace('/', '+') + "[" + string.Join(",", gi.GenericArguments.Select(ReflectionName)) + "]",
        ByReferenceType byRef => ReflectionName(byRef.ElementType) + "&",
        ArrayType array => ReflectionName(array.ElementType) + (array.IsVector ? "[]" : "[" + new string(',', array.Rank - 1) + "]"),
        PointerType pointer => ReflectionName(pointer.ElementType) + "*",
        _ => type.FullName.Replace('/', '+'),
    };

    private static string TypeIdentity(TypeReference? type) => type is null ? "<unresolved>" : type.FullName;

    private static string DescribeMethod(ExternMethodSig signature, TypeReference?[] refs)
    {
        var declaring = signature.DeclaringTypeId >= 0 && signature.DeclaringTypeId < refs.Length
            ? TypeIdentity(refs[signature.DeclaringTypeId])
            : $"<type#{signature.DeclaringTypeId}>";
        var parameters = signature.Params.Select(p =>
            p.IsGeneric
                ? (p.GenericName ?? "<generic>")
                : (p.TypeId >= 0 && p.TypeId < refs.Length ? TypeIdentity(refs[p.TypeId]) : $"<type#{p.TypeId}>"));
        return $"{declaring}::{signature.Name}({string.Join(",", parameters)})";
    }
}
