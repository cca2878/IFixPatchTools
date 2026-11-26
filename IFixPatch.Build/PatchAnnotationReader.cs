using Mono.Cecil;

namespace IFixPatch.Build;

internal sealed record DiscoveredBinding(
    MethodDefinition Target,
    MethodDefinition Implementation,
    PatchBinding Binding,
    bool IsPrimary,
    bool Override);

internal sealed record DiscoveredAnnotations(
    List<DiscoveredBinding> Bindings,
    Dictionary<string, string> TypeBindings);

/// <summary>
/// Reads compile-only <c>IFixPatch.Annotations</c> custom attributes (<c>[PatchTarget]</c>,
/// <c>[PatchExtension]</c>, <c>[assembly: PatchExclude]</c>) from implementation assemblies
/// without loading or referencing the annotations assembly at runtime.
/// </summary>
internal static class PatchAnnotationReader
{
    private const string PatchTargetAttr = "IFixPatch.Annotations.PatchTargetAttribute";
    private const string PatchExtensionAttr = "IFixPatch.Annotations.PatchExtensionAttribute";
    private const string PatchExcludeAttr = "IFixPatch.Annotations.PatchExcludeAttribute";

    public static DiscoveredAnnotations Discover(
        CecilModel.ImplementationAssemblySet implSet,
        ModuleDefinition targetModule)
    {
        var excludedTargets = ReadExclusions(implSet.Primary, targetModule);
        var typeBindings = new Dictionary<string, string>(StringComparer.Ordinal);
        var primaryBindings = new List<DiscoveredBinding>();
        var companionBindings = new List<DiscoveredBinding>();

        for (var asmIndex = 0; asmIndex < implSet.All.Count; asmIndex++)
        {
            var assembly = implSet.All[asmIndex];
            var isPrimary = asmIndex == 0;
            var module = assembly.MainModule;

            foreach (var type in module.AllTypes())
            {
                foreach (var extAttr in type.CustomAttributes.Where(a => a.AttributeType.FullName == PatchExtensionAttr))
                {
                    var targetTypeName = ResolveExtensionTarget(extAttr, targetModule);
                    if (typeBindings.TryGetValue(type.FullName, out var existing) && existing != targetTypeName)
                        throw new InvalidDataException(
                            $"Conflicting [PatchExtension] mappings for {type.FullName}: '{existing}' vs '{targetTypeName}'.");
                    typeBindings[type.FullName] = targetTypeName;
                }

                foreach (var method in type.Methods)
                {
                    foreach (var targetAttr in method.CustomAttributes.Where(a => a.AttributeType.FullName == PatchTargetAttr))
                    {
                        var targetMethod = ResolveTargetMethod(targetAttr, method, targetModule);
                        var expectedSlot = ReadIntProperty(targetAttr, "ExpectedSlot", -1);
                        var isOverride = ReadBoolProperty(targetAttr, "Override", false);
                        if (isOverride && !isPrimary)
                            throw new InvalidDataException(
                                $"[PatchTarget(Override = true)] on {method.FullName} is only allowed in the primary patch assembly.");

                        var binding = new PatchBinding
                        {
                            Target = targetMethod.FullName,
                            Implementation = method.FullName,
                            ExpectedSlot = expectedSlot >= 0 ? expectedSlot : null,
                        };
                        var entry = new DiscoveredBinding(targetMethod, method, binding, isPrimary, isOverride);
                        if (isPrimary) primaryBindings.Add(entry);
                        else companionBindings.Add(entry);
                    }
                }
            }
        }

        // Resolve primary overrides & assembly exclusions against companion bindings.
        var primaryOverrideTargets = primaryBindings
            .Where(b => b.Override)
            .Select(b => b.Target.FullName)
            .ToHashSet(StringComparer.Ordinal);

        var merged = new List<DiscoveredBinding>();
        var seenTargets = new Dictionary<string, DiscoveredBinding>(StringComparer.Ordinal);

        foreach (var entry in primaryBindings)
        {
            if (!seenTargets.TryAdd(entry.Target.FullName, entry))
                throw new InvalidDataException($"Duplicate [PatchTarget] binding for target: {entry.Target.FullName}");
            merged.Add(entry);
        }

        foreach (var entry in companionBindings)
        {
            if (excludedTargets.Contains(entry.Target.FullName))
                continue;
            if (primaryOverrideTargets.Contains(entry.Target.FullName))
                continue;
            if (!seenTargets.TryAdd(entry.Target.FullName, entry))
                throw new InvalidDataException(
                    $"Duplicate [PatchTarget] binding for target: {entry.Target.FullName} " +
                    $"(set Override = true on the primary binding or add [assembly: PatchExclude] to resolve).");
            merged.Add(entry);
        }

        return new DiscoveredAnnotations(merged, typeBindings);
    }

    private static HashSet<string> ReadExclusions(AssemblyDefinition primary, ModuleDefinition targetModule)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attr in primary.CustomAttributes.Where(a => a.AttributeType.FullName == PatchExcludeAttr))
        {
            if (attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is string sig)
            {
                excluded.Add(targetModule.FindMethod(sig).FullName);
                continue;
            }
            if (attr.ConstructorArguments.Count == 2 &&
                attr.ConstructorArguments[0].Value is TypeReference declType &&
                attr.ConstructorArguments[1].Value is string methodName)
            {
                var targetType = targetModule.FindType(declType.FullName);
                var candidates = targetType.Methods.Where(m => m.Name == methodName).ToList();
                var paramTypes = ReadTypeArrayProperty(attr, "ParameterTypes");
                if (paramTypes is not null)
                    candidates = FilterByParameterTypes(candidates, paramTypes);
                if (candidates.Count == 0)
                    throw new InvalidDataException(
                        $"[assembly: PatchExclude] target not found: {declType.FullName}::{methodName}");
                if (candidates.Count > 1)
                    throw new InvalidDataException(
                        $"[assembly: PatchExclude] target is ambiguous ({candidates.Count} overloads of {declType.FullName}::{methodName}); " +
                        "specify ParameterTypes or an exact Cecil signature.");
                excluded.Add(candidates[0].FullName);
                continue;
            }
            throw new InvalidDataException("Unsupported [assembly: PatchExclude] constructor form.");
        }
        return excluded;
    }

    private static string ResolveExtensionTarget(CustomAttribute attr, ModuleDefinition targetModule)
    {
        if (attr.ConstructorArguments.Count == 1)
        {
            var arg = attr.ConstructorArguments[0].Value;
            if (arg is TypeReference typeRef)
                return targetModule.FindType(typeRef.FullName).FullName;
            if (arg is string typeName && !string.IsNullOrWhiteSpace(typeName))
                return targetModule.FindType(typeName).FullName;
        }
        throw new InvalidDataException("Unsupported [PatchExtension] constructor form.");
    }

    private static MethodDefinition ResolveTargetMethod(
        CustomAttribute attr,
        MethodDefinition implementation,
        ModuleDefinition targetModule)
    {
        if (attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is string signature)
            return targetModule.FindMethod(signature);

        if (attr.ConstructorArguments.Count == 2 &&
            attr.ConstructorArguments[0].Value is TypeReference declType &&
            attr.ConstructorArguments[1].Value is string methodName)
        {
            var targetType = targetModule.FindType(declType.FullName);
            var byName = targetType.Methods.Where(m => m.Name == methodName).ToList();
            if (byName.Count == 0)
                throw new InvalidDataException(
                    $"[PatchTarget] on {implementation.FullName}: method '{methodName}' not found on {targetType.FullName}.");

            var paramTypes = ReadTypeArrayProperty(attr, "ParameterTypes");
            List<MethodDefinition> matches;
            if (paramTypes is not null)
            {
                matches = FilterByParameterTypes(byName, paramTypes);
            }
            else if (byName.Count == 1)
            {
                // Single overload: let BodyGrafter.ValidateAbi report exact ABI mismatches if any.
                matches = byName;
            }
            else
            {
                // Multiple overloads: infer from the implementation method's own ABI signature.
                matches = byName.Where(candidate => MatchesImplementationAbi(candidate, implementation)).ToList();
            }

            if (matches.Count == 1)
                return matches[0];
            if (matches.Count == 0)
            {
                var available = string.Join("; ", byName.Select(m => m.FullName));
                throw new InvalidDataException(
                    $"[PatchTarget] on {implementation.FullName}: no overload of {targetType.FullName}::{methodName} " +
                    $"matched the implementation signature. Available: {available}");
            }
            throw new InvalidDataException(
                $"[PatchTarget] on {implementation.FullName}: ambiguous overload resolution for {targetType.FullName}::{methodName}; " +
                "specify ParameterTypes or an exact Cecil signature.");
        }

        throw new InvalidDataException($"Unsupported [PatchTarget] constructor form on {implementation.FullName}.");
    }

    private static List<MethodDefinition> FilterByParameterTypes(
        List<MethodDefinition> candidates,
        TypeReference[] paramTypes) =>
        candidates.Where(m =>
            m.Parameters.Count == paramTypes.Length &&
            m.Parameters.Zip(paramTypes).All(pair =>
                BodyGrafter.SameSignatureType(pair.First.ParameterType, pair.Second))).ToList();

    private static bool MatchesImplementationAbi(MethodDefinition candidate, MethodDefinition implementation)
    {
        if (candidate.HasGenericParameters || candidate.DeclaringType.HasGenericParameters)
            return false;
        if (!BodyGrafter.SameSignatureType(candidate.ReturnType, implementation.ReturnType))
            return false;
        var expectedCount = candidate.Parameters.Count + (candidate.HasThis ? 1 : 0);
        if (implementation.Parameters.Count != expectedCount)
            return false;
        var offset = 0;
        if (candidate.HasThis)
        {
            TypeReference expectedSelf = candidate.DeclaringType.IsValueType
                ? new ByReferenceType(candidate.DeclaringType)
                : candidate.DeclaringType;
            if (!BodyGrafter.SameSignatureType(expectedSelf, implementation.Parameters[0].ParameterType))
                return false;
            offset = 1;
        }
        for (var i = 0; i < candidate.Parameters.Count; i++)
        {
            var tp = candidate.Parameters[i];
            var ip = implementation.Parameters[i + offset];
            if (!BodyGrafter.SameSignatureType(tp.ParameterType, ip.ParameterType) ||
                tp.IsOut != ip.IsOut ||
                tp.IsIn != ip.IsIn)
                return false;
        }
        return true;
    }

    private static int ReadIntProperty(CustomAttribute attr, string name, int defaultValue)
    {
        foreach (var prop in attr.Properties)
            if (prop.Name == name && prop.Argument.Value is int v)
                return v;
        return defaultValue;
    }

    private static bool ReadBoolProperty(CustomAttribute attr, string name, bool defaultValue)
    {
        foreach (var prop in attr.Properties)
            if (prop.Name == name && prop.Argument.Value is bool v)
                return v;
        return defaultValue;
    }

    private static TypeReference[]? ReadTypeArrayProperty(CustomAttribute attr, string name)
    {
        foreach (var prop in attr.Properties)
        {
            if (prop.Name != name) continue;
            if (prop.Argument.Value is CustomAttributeArgument[] items)
            {
                var result = new TypeReference[items.Length];
                for (var i = 0; i < items.Length; i++)
                {
                    if (items[i].Value is not TypeReference tr)
                        throw new InvalidDataException($"Invalid Type entry in {name} property.");
                    result[i] = tr;
                }
                return result;
            }
        }
        return null;
    }
}
