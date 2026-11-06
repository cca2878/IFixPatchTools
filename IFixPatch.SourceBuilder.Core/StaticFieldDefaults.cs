using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.SourceBuilder.Core;

internal static class StaticFieldDefaults
{
    public static void Materialize(TypeDefinition type)
    {
        var fields = type.Fields.Where(field => field.IsStatic && !field.IsLiteral
            && !field.HasFieldRVA && field.FieldType.IsValueType).ToArray();
        if (fields.Length == 0) return;

        var initializer = type.Methods.FirstOrDefault(method => method.IsConstructor && method.IsStatic);
        if (initializer is null)
        {
            initializer = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static
                | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig,
                type.Module.TypeSystem.Void);
            initializer.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            type.Methods.Add(initializer);
        }
        if (!initializer.HasBody || initializer.Body.Instructions.Count == 0)
            throw new NotSupportedException("Cannot initialize static value fields without a cctor body: " + type.FullName);

        // Keep explicit initializers and their ordering. Prefixing the defaults is
        // necessary even when a field has a later store: earlier code may read it.
        // Native IFix Initobj handles StaticFieldReference by storing the boxed
        // default directly, so no arithmetic on a null slot is required.
        var first = initializer.Body.Instructions[0];
        var il = initializer.Body.GetILProcessor();
        foreach (var field in fields)
        {
            il.InsertBefore(first, Instruction.Create(OpCodes.Ldsflda, field));
            il.InsertBefore(first, Instruction.Create(OpCodes.Initobj, field.FieldType));
        }
        initializer.Body.MaxStackSize = Math.Max(initializer.Body.MaxStackSize, 1);
    }
}
