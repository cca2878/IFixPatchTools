using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build;

/// <summary>
/// IFix <c>AnonymousStorey</c> allocates all primitive instance fields (<c>fieldTypes[k] == 0</c>)
/// inside a zeroed <c>Value[]</c> whose default tag is <c>ValueType.Integer</c> (Int32).
/// Reading an unassigned <c>long</c>, <c>ulong</c>, <c>float</c>, <c>double</c>, <c>IntPtr</c>,
/// or <c>UIntPtr</c> field before its first write therefore observes an Int32 tag in the VM.
/// Materializing explicit zero stores at the start of every non-chaining instance constructor
/// ensures the runtime VM tag matches the field's declared primitive type.
/// </summary>
internal static class InstanceFieldDefaults
{
    public static void Materialize(TypeDefinition type)
    {
        var fields = type.Fields
            .Where(field => !field.IsStatic && !field.IsLiteral && !field.HasFieldRVA && NeedsExplicitZeroTag(field.FieldType))
            .ToArray();
        if (fields.Length == 0) return;

        foreach (var ctor in type.Methods.Where(method => method.IsConstructor && !method.IsStatic && method.HasBody))
        {
            if (ctor.Body.Instructions.Count == 0 || ChainsToSameTypeConstructor(type, ctor))
                continue;

            ExpandShortBranches(ctor.Body);
            var first = ctor.Body.Instructions[0];
            var il = ctor.Body.GetILProcessor();
            foreach (var field in fields)
            {
                il.InsertBefore(first, Instruction.Create(OpCodes.Ldarg_0));
                foreach (var zeroInstruction in CreateZeroValue(field.FieldType))
                    il.InsertBefore(first, zeroInstruction);
                il.InsertBefore(first, Instruction.Create(OpCodes.Stfld, field));
            }
            ctor.Body.MaxStackSize = Math.Max(ctor.Body.MaxStackSize, 2);
        }
    }

    private static bool NeedsExplicitZeroTag(TypeReference type) =>
        EffectiveKind(type) is MetadataType.Int64 or MetadataType.UInt64
            or MetadataType.Single or MetadataType.Double
            or MetadataType.IntPtr or MetadataType.UIntPtr;

    private static MetadataType EffectiveKind(TypeReference type)
    {
        if (type.MetadataType is MetadataType.Int64 or MetadataType.UInt64
            or MetadataType.Single or MetadataType.Double
            or MetadataType.IntPtr or MetadataType.UIntPtr)
            return type.MetadataType;

        if (type.IsValueType && type.Resolve() is { IsEnum: true } enumType)
        {
            var underlying = enumType.Fields.FirstOrDefault(field => !field.IsStatic)?.FieldType.MetadataType;
            if (underlying is MetadataType.Int64 or MetadataType.UInt64)
                return underlying.Value;
        }
        return type.MetadataType;
    }

    private static Instruction[] CreateZeroValue(TypeReference type) => EffectiveKind(type) switch
    {
        MetadataType.Int64 or MetadataType.UInt64 => [Instruction.Create(OpCodes.Ldc_I8, 0L)],
        MetadataType.Single => [Instruction.Create(OpCodes.Ldc_R4, 0f)],
        MetadataType.Double => [Instruction.Create(OpCodes.Ldc_R8, 0d)],
        MetadataType.IntPtr => [Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Conv_I)],
        MetadataType.UIntPtr => [Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Conv_U)],
        _ => throw new InvalidOperationException("Unexpected primitive zero field type: " + type.FullName),
    };

    private static bool ChainsToSameTypeConstructor(TypeDefinition owner, MethodDefinition ctor)
    {
        foreach (var instruction in ctor.Body.Instructions)
        {
            if (instruction.OpCode.Code == Code.Call &&
                instruction.Operand is MethodReference callee &&
                callee.Name == ".ctor" &&
                callee.DeclaringType.FullName == owner.FullName)
                return true;
        }
        return false;
    }

    private static void ExpandShortBranches(MethodBody body)
    {
        foreach (var instruction in body.Instructions)
        {
            instruction.OpCode = instruction.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br,
                Code.Brfalse_S => OpCodes.Brfalse,
                Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq,
                Code.Bge_S => OpCodes.Bge,
                Code.Bgt_S => OpCodes.Bgt,
                Code.Ble_S => OpCodes.Ble,
                Code.Blt_S => OpCodes.Blt,
                Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Bge_Un_S => OpCodes.Bge_Un,
                Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_Un_S => OpCodes.Ble_Un,
                Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Leave_S => OpCodes.Leave,
                _ => instruction.OpCode,
            };
        }
    }
}
