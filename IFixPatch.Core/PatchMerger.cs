using System.Text.Json;

namespace IFixPatch.Core;

public enum PatchMergeConflictPolicy
{
    Fail,
    PreferLater,
}

public sealed class PatchMergeOptions
{
    public PatchMergeConflictPolicy ConflictPolicy { get; set; } = PatchMergeConflictPolicy.Fail;
}

public sealed class PatchMergeResult
{
    public PatchFile Merged { get; init; } = null!;
    public int InputPatches { get; init; }
    public List<string> OverriddenFixes { get; init; } = [];
}

/// <summary>
/// Losslessly merges two or more compatible InjectFix patches at the PatchFile / VM bytecode level,
/// remapping all side tables (ExternTypes, ExternMethods, Fields, StaticFields, InternStrings,
/// AnonStoreys, Methods, FixList, NewClasses) and instruction/EH operands.
/// </summary>
public static class PatchMerger
{
    private static readonly HashSet<string> TypeOperands =
    [
        "Ldtype", "Ldtoken", "Box", "Unbox", "Unbox_Any", "Castclass", "Isinst", "Newarr",
        "Initobj", "Ldobj", "Stobj", "Cpobj", "Constrained", "Sizeof", "Mkrefany",
        "Refanyval", "Ldelem_Any", "Stelem_Any", "Ldelema",
    ];

    private static readonly HashSet<string> AnonTypeOperands =
    [
        "Castclass", "Isinst", "Box", "Unbox", "Unbox_Any",
    ];

    public static PatchMergeResult Merge(
        IReadOnlyList<PatchFile> patches,
        OpCodeMap map,
        PatchMergeOptions? options = null)
    {
        options ??= new PatchMergeOptions();
        if (patches is null || patches.Count < 2)
            throw new ArgumentException("At least two patches are required for merge.", nameof(patches));
        if (map is null || map.IsEmpty)
            throw new InvalidDataException("Patch merge requires a valid opcode map to remap instruction operands.");

        for (var i = 0; i < patches.Count; i++)
        {
            var errors = PatchValidation.Validate(patches[i], map);
            if (errors.Count != 0)
                throw new InvalidDataException($"Input patch #{i} failed validation: {errors[0]}");
        }

        var first = patches[0];
        for (var i = 1; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p.Magic != first.Magic)
                throw new InvalidDataException($"Patch #{i} magic 0x{p.Magic:X16} differs from patch #0 magic 0x{first.Magic:X16}.");
            if (p.InterfaceBridgeType != first.InterfaceBridgeType)
                throw new InvalidDataException($"Patch #{i} InterfaceBridgeType '{p.InterfaceBridgeType}' differs from patch #0 '{first.InterfaceBridgeType}'.");
            if (p.WrapperManagerType != first.WrapperManagerType)
                throw new InvalidDataException($"Patch #{i} WrapperManagerType '{p.WrapperManagerType}' differs from patch #0 '{first.WrapperManagerType}'.");
            if (p.IdMapSuffix != first.IdMapSuffix)
                throw new InvalidDataException($"Patch #{i} IdMapSuffix '{p.IdMapSuffix}' differs from patch #0 '{first.IdMapSuffix}'.");
        }

        var merged = new PatchFile
        {
            Magic = first.Magic,
            InterfaceBridgeType = first.InterfaceBridgeType,
            WrapperManagerType = first.WrapperManagerType,
            IdMapSuffix = first.IdMapSuffix,
            FullyParsed = true,
            TrailingBytes = 0,
        };

        var typeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var externMethodIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var existingFieldIndex = new Dictionary<(int DeclTypeId, string Name), int>();
        var newFieldKeys = new HashSet<(int DeclTypeId, string Name)>();
        var newClassSet = new HashSet<string>(StringComparer.Ordinal);
        var fixIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var overriddenFixes = new List<string>();

        int InternType(string aqn)
        {
            if (typeIndex.TryGetValue(aqn, out var id)) return id;
            id = merged.ExternTypes.Count;
            merged.ExternTypes.Add(aqn);
            typeIndex[aqn] = id;
            return id;
        }

        int InternString(string value)
        {
            if (stringIndex.TryGetValue(value, out var id)) return id;
            id = merged.InternStrings.Count;
            merged.InternStrings.Add(value);
            stringIndex[value] = id;
            return id;
        }

        for (var patchIdx = 0; patchIdx < patches.Count; patchIdx++)
        {
            var src = patches[patchIdx];

            // 1. ExternTypes
            var typeMap = new int[src.ExternTypes.Count];
            for (var i = 0; i < src.ExternTypes.Count; i++)
                typeMap[i] = InternType(src.ExternTypes[i]);

            // 2. InternStrings
            var stringMap = new int[src.InternStrings.Count];
            for (var i = 0; i < src.InternStrings.Count; i++)
                stringMap[i] = InternString(src.InternStrings[i]);

            // 3. Allocate dense method IDs for all non-empty methods in this patch
            var methodMap = new int[src.Methods.Count];
            Array.Fill(methodMap, -1);
            for (var i = 0; i < src.Methods.Count; i++)
            {
                if (src.Methods[i].IsEmpty) continue;
                var newId = merged.Methods.Count;
                methodMap[i] = newId;
                merged.Methods.Add(new IFixMethod { Id = newId });
            }
            if (merged.Methods.Count > 65536)
                throw new InvalidDataException("Merged method table exceeds the 16-bit IFix call index limit (65536).");

            int MapMethod(int oldId) => oldId < 0 ? oldId : methodMap[oldId];

            // 4. ExternMethods (deduplicated after type remapping)
            var externMethodMap = new int[src.ExternMethods.Count];
            for (var i = 0; i < src.ExternMethods.Count; i++)
            {
                var remapped = RemapSignature(src.ExternMethods[i], typeMap);
                var key = SignatureKey(remapped);
                if (!externMethodIndex.TryGetValue(key, out var newId))
                {
                    newId = merged.ExternMethods.Count;
                    merged.ExternMethods.Add(remapped);
                    externMethodIndex[key] = newId;
                }
                externMethodMap[i] = newId;
            }
            if (merged.ExternMethods.Count > 65536)
                throw new InvalidDataException("Merged extern method table exceeds the 16-bit IFix call index limit (65536).");

            // 5. Fields (deduplicate existing fields; reject conflicting new fields)
            var fieldMap = new int[src.Fields.Count];
            for (var i = 0; i < src.Fields.Count; i++)
            {
                var f = src.Fields[i];
                var declId = typeMap[f.DeclaringTypeId];
                var key = (declId, f.Name);
                if (!f.IsNew)
                {
                    if (!existingFieldIndex.TryGetValue(key, out var newId))
                    {
                        newId = merged.Fields.Count;
                        merged.Fields.Add(new FieldEntry
                        {
                            IsNew = false,
                            DeclaringTypeId = declId,
                            Name = f.Name,
                            FieldTypeId = -1,
                            CctorId = -1,
                        });
                        existingFieldIndex[key] = newId;
                    }
                    fieldMap[i] = newId;
                }
                else
                {
                    if (!newFieldKeys.Add(key))
                        throw new InvalidDataException($"Conflicting new field '{merged.TypeName(declId)}::{f.Name}' across merged patches.");
                    var newId = merged.Fields.Count;
                    merged.Fields.Add(new FieldEntry
                    {
                        IsNew = true,
                        DeclaringTypeId = declId,
                        Name = f.Name,
                        FieldTypeId = typeMap[f.FieldTypeId],
                        CctorId = MapMethod(f.CctorId),
                    });
                    fieldMap[i] = newId;
                }
            }

            // 6. VM StaticFields (always appended per patch so independent patches keep isolated static storage)
            var staticFieldMap = new int[src.StaticFields.Count];
            for (var i = 0; i < src.StaticFields.Count; i++)
            {
                var sf = src.StaticFields[i];
                var newId = merged.StaticFields.Count;
                merged.StaticFields.Add(new StaticFieldEntry
                {
                    FieldTypeId = typeMap[sf.FieldTypeId],
                    CctorId = MapMethod(sf.CctorId),
                });
                staticFieldMap[i] = newId;
            }

            // 7. AnonStoreys (appended per patch)
            var storeyMap = new int[src.AnonStoreys.Count];
            for (var i = 0; i < src.AnonStoreys.Count; i++)
            {
                var a = src.AnonStoreys[i];
                var newId = merged.AnonStoreys.Count;
                var remapped = new AnonStorey
                {
                    CtorId = MapMethod(a.CtorId),
                    CtorParamNum = a.CtorParamNum,
                    HasInterfaces = a.HasInterfaces,
                    FieldTypes = a.FieldTypes.Select(enc => enc > 0 ? typeMap[enc - 1] + 1 : enc).ToList(),
                    Interfaces = a.Interfaces.Select(itf => new AnonStorey.ItfSlots
                    {
                        TypeId = typeMap[itf.TypeId],
                        MethodIds = itf.MethodIds.Select(MapMethod).ToList(),
                    }).ToList(),
                    VTable = a.VTable.Select(MapMethod).ToList(),
                };
                merged.AnonStoreys.Add(remapped);
                storeyMap[i] = newId;
            }

            // 8. NewClasses (reject duplicates)
            foreach (var cls in src.NewClasses)
            {
                if (!newClassSet.Add(cls))
                    throw new InvalidDataException($"Conflicting new class '{cls}' across merged patches.");
                merged.NewClasses.Add(cls);
            }

            // 9. Method bodies & exception handlers
            for (var i = 0; i < src.Methods.Count; i++)
            {
                if (src.Methods[i].IsEmpty) continue;
                var dstMethod = merged.Methods[methodMap[i]];
                dstMethod.Code = RemapInstructions(
                    src.Methods[i].Code, map, typeMap, stringMap, methodMap, externMethodMap, fieldMap, staticFieldMap, storeyMap);
                dstMethod.Handlers = src.Methods[i].Handlers.Select(h => new Eh
                {
                    HandlerType = h.HandlerType,
                    CatchTypeId = h.CatchTypeId >= 0 ? typeMap[h.CatchTypeId] : -1,
                    TryStart = h.TryStart,
                    TryEnd = h.TryEnd,
                    HandlerStart = h.HandlerStart,
                    HandlerEnd = h.HandlerEnd,
                }).ToList();
            }

            // 10. FixList with conflict policy
            var dis = new Disassembler(merged, map);
            foreach (var fix in src.FixList)
            {
                var remappedSig = RemapSignature(fix.Method, typeMap);
                var key = SignatureKey(remappedSig);
                var newMethodId = methodMap[fix.MethodId];
                if (fixIndexByKey.TryGetValue(key, out var existingFixIdx))
                {
                    var pretty = dis.FormatSig(remappedSig);
                    if (options.ConflictPolicy == PatchMergeConflictPolicy.Fail)
                        throw new InvalidDataException(
                            $"Fix conflict on '{pretty}' in patch #{patchIdx}. Pass --on-conflict prefer-later to let later patches override.");
                    merged.FixList[existingFixIdx] = new FixEntry { Method = remappedSig, MethodId = newMethodId };
                    overriddenFixes.Add(pretty);
                }
                else
                {
                    fixIndexByKey[key] = merged.FixList.Count;
                    merged.FixList.Add(new FixEntry { Method = remappedSig, MethodId = newMethodId });
                }
            }
        }

        PatchValidation.RequireValid(merged, map);
        return new PatchMergeResult
        {
            Merged = merged,
            InputPatches = patches.Count,
            OverriddenFixes = overriddenFixes,
        };
    }

    private static ExternMethodSig RemapSignature(ExternMethodSig src, int[] typeMap) => new()
    {
        IsGenericInstance = src.IsGenericInstance,
        DeclaringTypeId = typeMap[src.DeclaringTypeId],
        Name = src.Name,
        GenericArgTypeIds = src.GenericArgTypeIds.Select(id => typeMap[id]).ToList(),
        Params = src.Params.Select(p => new ExternMethodSig.Param
        {
            IsGeneric = p.IsGeneric,
            GenericName = p.GenericName,
            TypeId = p.IsGeneric ? -1 : typeMap[p.TypeId],
        }).ToList(),
    };

    private static string SignatureKey(ExternMethodSig sig) => JsonSerializer.Serialize(new
    {
        sig.DeclaringTypeId,
        sig.Name,
        sig.IsGenericInstance,
        Arguments = sig.GenericArgTypeIds,
        Parameters = sig.Params.Select(p => (p.IsGeneric, p.GenericName, p.TypeId)).ToArray(),
    }, new JsonSerializerOptions { IncludeFields = true });

    private static List<Instr> RemapInstructions(
        List<Instr> code,
        OpCodeMap map,
        int[] typeMap,
        int[] stringMap,
        int[] methodMap,
        int[] externMethodMap,
        int[] fieldMap,
        int[] staticFieldMap,
        int[] storeyMap)
    {
        var result = new List<Instr>(code.Count);
        for (var i = 0; i < code.Count;)
        {
            var ins = code[i];
            if (!map.TryName(ins.Code, out var name) || name is null)
                throw new InvalidDataException($"Unknown opcode {ins.Code} at pc={i} during merge.");

            if (name is "Ldc_I8" or "Ldc_R8")
            {
                result.Add(ins);
                result.Add(code[i + 1]);
                i += 2;
                continue;
            }
            if (name == "Switch")
            {
                var slots = (int)(((long)ins.Operand + 1) / 2);
                result.Add(ins);
                for (var s = 0; s < slots; s++) result.Add(code[i + 1 + s]);
                i += 1 + slots;
                continue;
            }

            var op = ins.Operand;
            if (name is "Call" or "Callvirt")
            {
                var high = op & ~0xFFFF;
                op = high | methodMap[op & 0xFFFF];
            }
            else if (name is "CallExtern" or "Newobj")
            {
                var high = op & ~0xFFFF;
                op = high | externMethodMap[op & 0xFFFF];
            }
            else if (name is "Ldftn" or "Ldvirtftn")
            {
                op = externMethodMap[op];
            }
            else if (name == "Ldstr")
            {
                op = stringMap[op];
            }
            else if (name == "Newanon")
            {
                op = storeyMap[op];
            }
            else if (name is "Ldfld" or "Stfld" or "Ldflda")
            {
                if (op >= 0) op = fieldMap[op];
            }
            else if (name is "Ldsfld" or "Stsfld" or "Ldsflda")
            {
                op = op >= 0 ? fieldMap[op] : ~staticFieldMap[~op];
            }
            else if (TypeOperands.Contains(name))
            {
                op = op < 0 && AnonTypeOperands.Contains(name)
                    ? ~storeyMap[~op]
                    : typeMap[op];
            }

            result.Add(new Instr { Code = ins.Code, Operand = op });
            i++;
        }
        return result;
    }
}
