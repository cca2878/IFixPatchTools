using Mono.Cecil;

namespace IFixPatch.Build;

// Unity's Mono/IL2CPP core libraries sometimes own BCL types in mscorlib/netstandard/System.Private.CoreLib
// that the desktop net471 contract owns in System.dll or System.Core.dll. Only adapt signed core framework
// references for the compiler view, then restore the target's exact owner before grafting.
internal static class FrameworkTypeRelocations
{
    private static readonly HashSet<string> SignedFrameworkTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "b77a5c561934e089", // ECMA / .NET Framework mscorlib & System
        "7cec85d7bea7798e", // Silverlight / CoreLib / System.Private.CoreLib
        "b03f5f7f11d50a3a", // MS / System.Core / netstandard
        "cc7b13ffcd2ddd51", // netstandard 2.0 facade
    };

    private static readonly HashSet<string> CoreSourceAssemblies = new(StringComparer.Ordinal)
    {
        "mscorlib",
        "System",
        "System.Core",
        "netstandard",
        "System.Private.CoreLib",
    };

    private static readonly Dictionary<string, string> DesktopOwners = new(StringComparer.Ordinal)
    {
        ["System.Collections.Generic.Stack`1"] = "System",
        ["System.Collections.Generic.Queue`1"] = "System",
        ["System.Collections.Generic.LinkedList`1"] = "System",
        ["System.Collections.Generic.LinkedListNode`1"] = "System",
        ["System.Collections.Generic.SortedDictionary`2"] = "System",
        ["System.Collections.Generic.SortedList`2"] = "System",
        ["System.Collections.Generic.SortedSet`1"] = "System",
        ["System.Collections.Generic.HashSet`1"] = "System.Core",
        ["System.Collections.Generic.ISet`1"] = "System",
        ["System.Uri"] = "System",
    };

    private static bool IsKnown(TypeReference type, out string desktopAssembly)
    {
        if (DesktopOwners.TryGetValue(type.FullName, out desktopAssembly!)
            && type.Scope is AssemblyNameReference assembly
            && CoreSourceAssemblies.Contains(assembly.Name)
            && string.IsNullOrEmpty(assembly.Culture)
            && assembly.PublicKeyToken is { Length: > 0 } token
            && SignedFrameworkTokens.Contains(Convert.ToHexStringLower(token)))
        {
            return true;
        }
        desktopAssembly = "";
        return false;
    }

    internal static void ForCompilation(ModuleDefinition module)
    {
        var relocated = new List<(TypeReference Type, string DesktopAssembly)>();
        foreach (var type in module.GetTypeReferences())
            if (IsKnown(type, out var desktop) && type.Scope.Name != desktop)
                relocated.Add((type, desktop));
        if (relocated.Count == 0) return;

        foreach (var group in relocated.GroupBy(item => item.DesktopAssembly, StringComparer.Ordinal))
        {
            var assemblyRef = EnsureDesktopReference(module, group.Key);
            foreach (var (type, _) in group)
                type.Scope = assemblyRef;
        }
    }

    internal static void ForTarget(ModuleDefinition implementation, ModuleDefinition target)
    {
        var owners = target.GetTypeReferences()
            .Where(type => IsKnown(type, out _))
            .GroupBy(type => type.FullName)
            .ToDictionary(
                group => group.Key,
                group => group.Select(type => type.Scope).DistinctBy(scope => scope.ToString()).ToList(),
                StringComparer.Ordinal);

        foreach (var type in implementation.GetTypeReferences().Where(t => IsKnown(t, out _)))
        {
            if (!owners.TryGetValue(type.FullName, out var scopes)) continue;
            if (scopes.Count != 1)
                throw new InvalidDataException($"Ambiguous target framework owner for {type.FullName}.");
            type.Scope = implementation.ImportReference(new TypeReference(type.Namespace, type.Name, target, scopes[0])).Scope;
        }
    }

    private static AssemblyNameReference EnsureDesktopReference(ModuleDefinition module, string assemblyName)
    {
        var existing = module.AssemblyReferences.FirstOrDefault(assembly =>
            assembly.Name == assemblyName
            && assembly.Version == new Version(4, 0, 0, 0)
            && assembly.PublicKeyToken is { Length: > 0 } token
            && Convert.ToHexStringLower(token) == "b77a5c561934e089");
        if (existing is not null)
            return existing;

        var reference = new AssemblyNameReference(assemblyName, new Version(4, 0, 0, 0))
        {
            PublicKeyToken = Convert.FromHexString("b77a5c561934e089"),
        };
        module.AssemblyReferences.Add(reference);
        return reference;
    }
}
