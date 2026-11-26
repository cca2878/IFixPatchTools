using System.Buffers.Binary;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IFixPatch.Build;

/// <summary>
/// Lowers compiler-emitted RVA constant array initializations
/// (<c>newarr T; dup; ldtoken &lt;RVA field&gt;; call RuntimeHelpers::InitializeArray</c>)
/// into explicit element stores. InjectFix does not support <c>ldtoken &lt;field&gt;</c> or
/// PE data-section RVA fields, so lowering before graph discovery eliminates both the
/// <c>InitializeArray</c> call and any reference to <c>&lt;PrivateImplementationDetails&gt;</c>.
/// </summary>
internal static class RvaArrayLowering
{
    public static int LowerModule(ModuleDefinition implementationModule)
    {
        var lowered = 0;
        foreach (var type in implementationModule.AllTypes())
            foreach (var method in type.Methods)
                if (method.HasBody)
                    lowered += LowerMethod(method, implementationModule);
        return lowered;
    }

    private static int LowerMethod(MethodDefinition method, ModuleDefinition implementationModule)
    {
        var body = method.Body;
        var instructions = body.Instructions;
        if (instructions.Count < 4) return 0;

        var protectedTargets = CollectBranchAndHandlerTargets(body);
        var implementationAssemblyName = implementationModule.Assembly.Name.Name;
        var lowered = 0;

        for (var i = 0; i <= instructions.Count - 4; i++)
        {
            var newarr = instructions[i];
            if (newarr.OpCode.Code != Code.Newarr || newarr.Operand is not TypeReference elementType)
                continue;

            var dup = instructions[i + 1];
            var ldtoken = instructions[i + 2];
            var call = instructions[i + 3];

            if (dup.OpCode.Code != Code.Dup ||
                ldtoken.OpCode.Code != Code.Ldtoken ||
                ldtoken.Operand is not FieldReference fieldReference ||
                call.OpCode.Code != Code.Call ||
                call.Operand is not MethodReference methodReference ||
                !IsInitializeArray(methodReference))
                continue;

            if (protectedTargets.Contains(dup) || protectedTargets.Contains(ldtoken) || protectedTargets.Contains(call))
                continue;

            if (AssemblyNameOf(fieldReference.DeclaringType.Scope) != implementationAssemblyName)
                continue;

            var field = fieldReference.Resolve();
            if (field is null || !field.HasFieldRVA || field.InitialValue is not { Length: > 0 } raw)
                continue;

            var primitive = ResolvePrimitiveMetadataType(elementType);
            if (primitive is null)
                continue;

            var elementSize = SizeOf(primitive.Value);
            if (elementSize == 0 || raw.Length % elementSize != 0)
                continue;

            var count = raw.Length / elementSize;
            if (i > 0 && TryReadConstantInt32(instructions[i - 1], out var arrayLength) && arrayLength < count)
                continue;

            if (lowered == 0)
                ExpandShortBranches(body);

            var replacements = BuildElementStores(primitive.Value, raw, count);
            var il = body.GetILProcessor();

            // Replace dup, ldtoken, call while keeping newarr (and any target pointing to newarr) intact.
            var after = call.Next;
            il.Remove(dup);
            il.Remove(ldtoken);
            il.Remove(call);
            foreach (var replacement in replacements)
            {
                if (after is not null) il.InsertBefore(after, replacement);
                else il.Append(replacement);
            }

            // dup + ldc.i4 + ldc.<val> adds at most 3 slots over the array reference vs 2 for dup + ldtoken.
            body.MaxStackSize = Math.Max(body.MaxStackSize + 2, 4);
            i += replacements.Count;
            lowered++;
        }

        return lowered;
    }

    private static bool IsInitializeArray(MethodReference method) =>
        method.Name == "InitializeArray" &&
        method.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers" &&
        method.Parameters.Count == 2 &&
        method.Parameters[0].ParameterType.FullName == "System.Array" &&
        method.Parameters[1].ParameterType.FullName == "System.RuntimeFieldHandle";

    private static MetadataType? ResolvePrimitiveMetadataType(TypeReference elementType)
    {
        var metadataType = elementType.MetadataType;
        if (IsSupportedPrimitive(metadataType))
            return metadataType;

        if (elementType.IsValueType && elementType.Resolve() is { IsEnum: true } enumType)
        {
            var underlying = enumType.Fields.FirstOrDefault(field => !field.IsStatic)?.FieldType.MetadataType;
            if (underlying is { } value && IsSupportedPrimitive(value))
                return value;
        }
        return null;
    }

    private static bool IsSupportedPrimitive(MetadataType type) => type is
        MetadataType.Boolean or MetadataType.SByte or MetadataType.Byte or
        MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Char or
        MetadataType.Int32 or MetadataType.UInt32 or
        MetadataType.Int64 or MetadataType.UInt64 or
        MetadataType.Single or MetadataType.Double;

    private static int SizeOf(MetadataType type) => type switch
    {
        MetadataType.Boolean or MetadataType.SByte or MetadataType.Byte => 1,
        MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Char => 2,
        MetadataType.Int32 or MetadataType.UInt32 or MetadataType.Single => 4,
        MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Double => 8,
        _ => 0,
    };

    private static List<Instruction> BuildElementStores(MetadataType kind, byte[] raw, int count)
    {
        var instructions = new List<Instruction>();
        var size = SizeOf(kind);
        var span = raw.AsSpan();

        for (var index = 0; index < count; index++)
        {
            var slice = span.Slice(index * size, size);
            Instruction loadValue;
            OpCode storeOp;

            switch (kind)
            {
                case MetadataType.Boolean:
                    if (slice[0] == 0) continue;
                    loadValue = Instruction.Create(OpCodes.Ldc_I4, 1);
                    storeOp = OpCodes.Stelem_I1;
                    break;
                case MetadataType.SByte:
                    if (slice[0] == 0) continue;
                    loadValue = Instruction.Create(OpCodes.Ldc_I4, (int)unchecked((sbyte)slice[0]));
                    storeOp = OpCodes.Stelem_I1;
                    break;
                case MetadataType.Byte:
                    if (slice[0] == 0) continue;
                    loadValue = Instruction.Create(OpCodes.Ldc_I4, (int)slice[0]);
                    storeOp = OpCodes.Stelem_I1;
                    break;
                case MetadataType.Int16:
                    {
                        var value = BinaryPrimitives.ReadInt16LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I4, (int)value);
                        storeOp = OpCodes.Stelem_I2;
                        break;
                    }
                case MetadataType.UInt16:
                case MetadataType.Char:
                    {
                        var value = BinaryPrimitives.ReadUInt16LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I4, (int)value);
                        storeOp = OpCodes.Stelem_I2;
                        break;
                    }
                case MetadataType.Int32:
                    {
                        var value = BinaryPrimitives.ReadInt32LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I4, value);
                        storeOp = OpCodes.Stelem_I4;
                        break;
                    }
                case MetadataType.UInt32:
                    {
                        var value = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I4, unchecked((int)value));
                        storeOp = OpCodes.Stelem_I4;
                        break;
                    }
                case MetadataType.Int64:
                    {
                        var value = BinaryPrimitives.ReadInt64LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I8, value);
                        storeOp = OpCodes.Stelem_I8;
                        break;
                    }
                case MetadataType.UInt64:
                    {
                        var value = BinaryPrimitives.ReadUInt64LittleEndian(slice);
                        if (value == 0) continue;
                        loadValue = Instruction.Create(OpCodes.Ldc_I8, unchecked((long)value));
                        storeOp = OpCodes.Stelem_I8;
                        break;
                    }
                case MetadataType.Single:
                    {
                        var bits = BinaryPrimitives.ReadInt32LittleEndian(slice);
                        if (bits == 0) continue; // Preserve -0.0f (sign bit set).
                        loadValue = Instruction.Create(OpCodes.Ldc_R4, BitConverter.Int32BitsToSingle(bits));
                        storeOp = OpCodes.Stelem_R4;
                        break;
                    }
                case MetadataType.Double:
                    {
                        var bits = BinaryPrimitives.ReadInt64LittleEndian(slice);
                        if (bits == 0) continue; // Preserve -0.0d (sign bit set).
                        loadValue = Instruction.Create(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(bits));
                        storeOp = OpCodes.Stelem_R8;
                        break;
                    }
                default:
                    throw new InvalidOperationException("Unexpected primitive array element kind: " + kind);
            }

            instructions.Add(Instruction.Create(OpCodes.Dup));
            instructions.Add(Instruction.Create(OpCodes.Ldc_I4, index));
            instructions.Add(loadValue);
            instructions.Add(Instruction.Create(storeOp));
        }

        return instructions;
    }

    private static bool TryReadConstantInt32(Instruction instruction, out int value)
    {
        switch (instruction.OpCode.Code)
        {
            case Code.Ldc_I4_M1: value = -1; return true;
            case Code.Ldc_I4_0: value = 0; return true;
            case Code.Ldc_I4_1: value = 1; return true;
            case Code.Ldc_I4_2: value = 2; return true;
            case Code.Ldc_I4_3: value = 3; return true;
            case Code.Ldc_I4_4: value = 4; return true;
            case Code.Ldc_I4_5: value = 5; return true;
            case Code.Ldc_I4_6: value = 6; return true;
            case Code.Ldc_I4_7: value = 7; return true;
            case Code.Ldc_I4_8: value = 8; return true;
            case Code.Ldc_I4_S: value = (sbyte)instruction.Operand; return true;
            case Code.Ldc_I4: value = (int)instruction.Operand; return true;
            default: value = 0; return false;
        }
    }

    private static HashSet<Instruction> CollectBranchAndHandlerTargets(MethodBody body)
    {
        var targets = new HashSet<Instruction>();
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand is Instruction target) targets.Add(target);
            else if (instruction.Operand is Instruction[] switchTargets)
                foreach (var item in switchTargets) targets.Add(item);
        }
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.TryStart is not null) targets.Add(handler.TryStart);
            if (handler.TryEnd is not null) targets.Add(handler.TryEnd);
            if (handler.HandlerStart is not null) targets.Add(handler.HandlerStart);
            if (handler.HandlerEnd is not null) targets.Add(handler.HandlerEnd);
            if (handler.FilterStart is not null) targets.Add(handler.FilterStart);
        }
        return targets;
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

    private static string? AssemblyNameOf(IMetadataScope scope) => scope switch
    {
        AssemblyNameReference assembly => assembly.Name,
        ModuleDefinition module => module.Assembly.Name.Name,
        ModuleReference module => Path.GetFileNameWithoutExtension(module.Name),
        _ => null,
    };
}
