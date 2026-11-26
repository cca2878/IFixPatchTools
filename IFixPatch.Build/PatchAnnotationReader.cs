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
/// <c>[assembly: PatchBind]</c>, <c>[PatchExtension]</c>, <c>[assembly: PatchExclude]</c>)
/// from implementation assemblies without loading or referencing the annotations assembly at runtime.
/// </summary>
internal static class PatchAnnotationReader
{
    private const string PatchTargetAttr = "IFixPatch.Annotations.PatchTargetAttribute";
    private const string PatchBindAttr = "IFixPatch.Annotations.PatchBindAttribute";
    private const string PatchExtensionAttr = "IFixPatch.Annotations.PatchExtensionAttribute";
    private const string PatchExcludeAttr = "IFixPatch.Annotations.PatchExcludeAttribute";

    public static DiscoveredAnnotations Discover(
        CecilModel.ImplementationAssemblySet implSet,
        ModuleDefinition targetModule)
    {
        var excludedTargets = ReadExclusions(implSet.Primary, targetModule);
        var typeBindings = new Dictionary<string, string>(StringComparer.Ordinal);
        var allCandidates = new List<DiscoveredBinding>();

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
                        allCandidates.Add(new DiscoveredBinding(targetMethod, method, binding, isPrimary, isOverride));
                    }
                }
            }
        }

        // Assembly-level explicit bindings on the primary assembly (zero-forwarding-overhead binds).
        foreach (var bindAttr in implSet.Primary.CustomAttributes.Where(a => a.AttributeType.FullName == PatchBindAttr))
            allCandidates.Add(ResolvePatchBind(bindAttr, implSet, targetModule));

        // Unified resolution across both single-assembly and <ProjectReference> multi-assembly graphs:
        // - Exactly one Override = true binding (from primary) supersedes all non-override bindings for that target.
        // - Multiple Override = true bindings for the same target fail.
        // - [assembly: PatchExclude] suppresses all non-override bindings for that target (same-assembly or companion).
        // - Multiple remaining non-override bindings for the same target fail.
        var resolved = new List<DiscoveredBinding>();
        var grouped = allCandidates.GroupBy(b => b.Target.FullName, StringComparer.Ordinal);
        foreach (var group in grouped)
        {
            var overrides = group.Where(b => b.Override).ToList();
            if (overrides.Count > 1)
                throw new InvalidDataException(
                    $"Duplicate overriding patch binding for target: {group.Key}");
            if (overrides.Count == 1)
            {
                resolved.Add(overrides[0]);
                continue;
            }

            if (excludedTargets.Contains(group.Key))
                continue;

            var normals = group.ToList();
            if (normals.Count > 1)
                throw new InvalidDataException(
                    $"Duplicate [PatchTarget] binding for target: {group.Key} " +
                    $"(set Override = true on the primary binding or add [assembly: PatchExclude] to resolve).");

            resolved.Add(normals[0]);
        }

        return new DiscoveredAnnotations(resolved, typeBindings);
    }

    private static DiscoveredBinding ResolvePatchBind(
        CustomAttribute attr,
        CecilModel.ImplementationAssemblySet implSet,
        ModuleDefinition targetModule)
    {
        var expectedSlot = ReadIntProperty(attr, "ExpectedSlot", -1);
        var isOverride = ReadBoolProperty(attr, "Override", false);
        var paramTypes = ReadTypeArrayProperty(attr, "ParameterTypes");

        MethodDefinition targetMethod;
        MethodDefinition implMethod;

        if (attr.ConstructorArguments.Count == 2 &&
            attr.ConstructorArguments[0].Value is string targetSig &&
            attr.ConstructorArguments[1].Value is string implSig)
        {
            targetMethod = targetModule.FindMethod(targetSig);
            implMethod = implSet.FindMethod(implSig);
        }
        else if (attr.ConstructorArguments.Count == 3 &&
                 attr.ConstructorArguments[0].Value is string targetSig3 &&
                 attr.ConstructorArguments[1].Value is TypeReference implDeclType3 &&
                 attr.ConstructorArguments[2].Value is string implName3)
        {
            targetMethod = targetModule.FindMethod(targetSig3);
            implMethod = ResolveImplementationMethod(implSet, implDeclType3, implName3, targetMethod);
        }
        else if (attr.ConstructorArguments.Count == 4 &&
                 attr.ConstructorArguments[0].Value is TypeReference targetDeclType &&
                 attr.ConstructorArguments[1].Value is string targetName &&
                 attr.ConstructorArguments[2].Value is TypeReference implDeclType &&
                 attr.ConstructorArguments[3].Value is string implName)
        {
            var targetType = targetModule.FindType(targetDeclType.FullName);
            var targetCandidates = targetType.Methods.Where(m => m.Name == targetName).ToList();
            if (targetCandidates.Count == 0)
                throw new InvalidDataException(
                    $"[assembly: PatchBind] target method '{targetName}' not found on {targetType.FullName}.");
            if (paramTypes is not null)
                targetCandidates = FilterByParameterTypes(targetCandidates, paramTypes);

            var implType = implSet.FindType(implDeclType.FullName);
            var implCandidates = implType.Methods.Where(m => m.Name == implName).ToList();
            if (implCandidates.Count == 0)
                throw new InvalidDataException(
                    $"[assembly: PatchBind] implementation method '{implName}' not found on {implType.FullName}.");

            if (targetCandidates.Count == 1 && implCandidates.Count == 1)
            {
                targetMethod = targetCandidates[0];
                implMethod = implCandidates[0];
            }
            else
            {
                var pairs = (
                    from t in targetCandidates
                    from i in implCandidates
                    where MatchesImplementationAbi(t, i)
                    select (Target: t, Impl: i)).ToList();
                if (pairs.Count == 0)
                    throw new InvalidDataException(
                        $"[assembly: PatchBind] no ABI-compatible overload pair matched {targetType.FullName}::{targetName} -> {implType.FullName}::{implName}.");
                if (pairs.Count > 1)
                    throw new InvalidDataException(
                        $"[assembly: PatchBind] ambiguous overload pair for {targetType.FullName}::{targetName} -> {implType.FullName}::{implName}; " +
                        "specify ParameterTypes or exact Cecil signatures.");
                targetMethod = pairs[0].Target;
                implMethod = pairs[0].Impl;
            }
        }
        else
        {
            throw new InvalidDataException("Unsupported [assembly: PatchBind] constructor form.");
        }

        var binding = new PatchBinding
        {
            Target = targetMethod.FullName,
            Implementation = implMethod.FullName,
            ExpectedSlot = expectedSlot >= 0 ? expectedSlot : null,
        };
        return new DiscoveredBinding(targetMethod, implMethod, binding, IsPrimary: true, Override: isOverride);
    }

    private static MethodDefinition ResolveImplementationMethod(
        CecilModel.ImplementationAssemblySet implSet,
        TypeReference implDeclType,
        string implName,
        MethodDefinition targetMethod)
    {
        var implType = implSet.FindType(implDeclType.FullName);
        var candidates = implType.Methods.Where(m => m.Name == implName).ToList();
        if (candidates.Count == 0)
            throw new InvalidDataException(
                $"[assembly: PatchBind] implementation method '{implName}' not found on {implType.FullName}.");
        if (candidates.Count == 1)
            return candidates[0];
        var matched = candidates.Where(c => MatchesImplementationAbi(targetMethod, c)).ToList();
        if (matched.Count == 1)
            return matched[0];
        if (matched.Count == 0)
            throw new InvalidDataException(
                $"[assembly: PatchBind] no overload of {implType.FullName}::{implName} matches target {targetMethod.FullName}.");
        throw new InvalidDataException(
            $"[assembly: PatchBind] ambiguous implementation overload {implType.FullName}::{implName} for target {targetMethod.FullName}.");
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
