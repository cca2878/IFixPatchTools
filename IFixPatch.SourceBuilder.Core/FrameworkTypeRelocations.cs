using Mono.Cecil;

namespace IFixPatch.SourceBuilder.Core;

// Unity's core library owns these collections; the desktop net471 contract
// owns them in System.dll. Only adapt the compiler view, then restore the
// target's exact owner before grafting. Other type/assembly identities stay strict.
internal static class FrameworkTypeRelocations
{
    private static bool IsKnown(TypeReference type) =>
        type.FullName is "System.Collections.Generic.Stack`1" or "System.Collections.Generic.Queue`1"
        && type.Scope is AssemblyNameReference assembly
        && assembly.Name is "mscorlib" or "System"
        && (assembly.Version == new Version(2, 0, 0, 0) || assembly.Version == new Version(4, 0, 0, 0))
        && string.IsNullOrEmpty(assembly.Culture)
        && Convert.ToHexStringLower(assembly.PublicKeyToken ?? []) is "b77a5c561934e089" or "7cec85d7bea7798e";

    internal static void ForCompilation(ModuleDefinition module)
    {
        var types = module.GetTypeReferences().Where(IsKnown).ToList();
        if (types.Count == 0) return;
        var system = module.AssemblyReferences.FirstOrDefault(assembly => assembly.Name == "System"
            && assembly.Version == new Version(4, 0, 0, 0)
            && Convert.ToHexStringLower(assembly.PublicKeyToken ?? []) == "b77a5c561934e089");
        if (system is null)
        {
            system = new AssemblyNameReference("System", new Version(4, 0, 0, 0))
                { PublicKeyToken = Convert.FromHexString("b77a5c561934e089") };
            module.AssemblyReferences.Add(system);
        }
        foreach (var type in types) type.Scope = system;
    }

    internal static void ForTarget(ModuleDefinition implementation, ModuleDefinition target)
    {
        var owners = target.GetTypeReferences().Where(IsKnown).GroupBy(type => type.FullName)
            .ToDictionary(group => group.Key, group => group.Select(type => type.Scope)
                .DistinctBy(scope => scope.ToString()).ToList(), StringComparer.Ordinal);
        foreach (var type in implementation.GetTypeReferences().Where(IsKnown))
        {
            if (!owners.TryGetValue(type.FullName, out var scopes)) continue;
            if (scopes.Count != 1)
                throw new InvalidDataException($"Ambiguous target framework owner for {type.FullName}.");
            type.Scope = implementation.ImportReference(new TypeReference(type.Namespace, type.Name, target, scopes[0])).Scope;
        }
    }
}
