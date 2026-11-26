// Compiled alongside unmodified upstream InjectFix Source/VSProj/Src/Core/*.cs
// into IFixPatch.VmHarness.Runtime.dll. Zero game-specific bindings.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using IFix.Core;

namespace IFix.Core
{
    // Satisfies obsolete static global forwarders at the bottom of upstream VirtualMachine.cs
    // without pulling Unity-dependent PatchManager.cs into the standalone offline harness.
    public static class PatchManager
    {
        public static void Load(Stream stream, bool checkNew = true) =>
            throw new NotSupportedException("Use IFixPatch.VmHarness.VmHarnessSession to load patches offline.");

        public static void Unload(Assembly assembly) =>
            throw new NotSupportedException("Use IFixPatch.VmHarness.VmHarnessSession.Dispose() to unload offline sessions.");
    }
}

namespace IFixPatch.VmHarness.Runtime
{
    public sealed class VmProbeSnapshot
    {
        public long Steps { get; set; }
        public int LastMethodId { get; set; } = -1;
        public int LastPc { get; set; } = -1;
        public string LastOpCode { get; set; } = "";
        public int LastOperand { get; set; }
        public int PeakStackDepth { get; set; }
        public List<string> MissingExterns { get; set; } = new List<string>();
        public List<int> NullStaticValueSlots { get; set; } = new List<int>();
        public List<string> CallTrace { get; set; } = new List<string>();
    }

    public static class VmObserver
    {
        [ThreadStatic]
        private static VmProbeSnapshot _current;

        [ThreadStatic]
        private static int _maxTraceEntries;

        internal static void Begin(VmProbeSnapshot snapshot, int maxTraceEntries)
        {
            _current = snapshot;
            _maxTraceEntries = maxTraceEntries;
        }

        internal static void End()
        {
            _current = null;
        }

        public static void OnStep(VirtualMachine vm, int methodId, int pc, Code code, int operand, int stackDepth)
        {
            var probe = _current;
            if (probe == null) return;

            probe.Steps++;
            probe.LastMethodId = methodId;
            probe.LastPc = pc;
            probe.LastOpCode = code.ToString();
            probe.LastOperand = operand;
            if (stackDepth > probe.PeakStackDepth)
                probe.PeakStackDepth = stackDepth;

            // pc=0 is the StackSpace prologue consumed before the switch loop; pc=1 is the first executed body instruction.
            if (pc == 1 && _maxTraceEntries > 0 && probe.CallTrace.Count < _maxTraceEntries)
                probe.CallTrace.Add("method#" + methodId);

            if ((code == Code.CallExtern || code == Code.Newobj) && vm.ExternMethods != null)
            {
                var idx = operand & 0xFFFF;
                if (idx < 0 || idx >= vm.ExternMethods.Length || vm.ExternMethods[idx] == null)
                {
                    var entry = "method#" + methodId + "@pc=" + pc + ":extern#" + idx;
                    if (!probe.MissingExterns.Contains(entry))
                        probe.MissingExterns.Add(entry);
                }
            }

            if (code == Code.Ldsfld && operand < 0 && vm.staticFieldTypes != null && vm.staticFields != null)
            {
                var slot = -operand - 1;
                if (slot >= 0 && slot < vm.staticFieldTypes.Length &&
                    vm.staticFieldTypes[slot] != null &&
                    vm.staticFieldTypes[slot].IsValueType &&
                    vm.staticFields[slot] == null)
                {
                    if (!probe.NullStaticValueSlots.Contains(slot))
                        probe.NullStaticValueSlots.Add(slot);
                }
            }
        }
    }

    public sealed class RuntimeHostBindings
    {
        private readonly Dictionary<string, Type> _typeOverrides = new Dictionary<string, Type>(StringComparer.Ordinal);
        private readonly List<KeyValuePair<string, Type>> _typePrefixOverrides = new List<KeyValuePair<string, Type>>();
        private readonly Dictionary<string, MethodBase> _methodOverrides = new Dictionary<string, MethodBase>(StringComparer.Ordinal);
        private readonly Dictionary<string, FieldInfo> _fieldOverrides = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        private readonly List<Assembly> _searchAssemblies = new List<Assembly>();

        public void MapType(string aqnOrFullName, Type target)
        {
            if (aqnOrFullName.EndsWith(",", StringComparison.Ordinal))
                _typePrefixOverrides.Add(new KeyValuePair<string, Type>(aqnOrFullName, target));
            else
                _typeOverrides[aqnOrFullName] = target;
        }

        public void MapMethod(string declaringTypeName, string methodName, MethodBase target)
        {
            _methodOverrides[declaringTypeName + "::" + methodName] = target;
        }

        public void MapField(string declaringTypeName, string fieldName, FieldInfo target)
        {
            _fieldOverrides[declaringTypeName + "::" + fieldName] = target;
        }

        public void AddAssembly(Assembly assembly)
        {
            if (assembly != null && !_searchAssemblies.Contains(assembly))
                _searchAssemblies.Add(assembly);
        }

        internal Type ResolveType(string aqn)
        {
            if (_typeOverrides.TryGetValue(aqn, out var exact))
                return exact;

            var shortName = StripAssembly(aqn);
            if (_typeOverrides.TryGetValue(shortName, out var byName))
                return byName;

            foreach (var kv in _typePrefixOverrides)
                if (aqn.StartsWith(kv.Key, StringComparison.Ordinal))
                    return kv.Value;

            foreach (var asm in _searchAssemblies)
            {
                var found = asm.GetType(shortName, false);
                if (found != null) return found;
            }

            try
            {
                var resolved = Type.GetType(
                    aqn,
                    name => _searchAssemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                            ?? typeof(object).Assembly,
                    (asm, name, ignoreCase) =>
                    {
                        foreach (var candidate in _searchAssemblies)
                        {
                            var t = candidate.GetType(name, false, ignoreCase);
                            if (t != null) return t;
                        }
                        return asm?.GetType(name, false, ignoreCase)
                               ?? typeof(object).Assembly.GetType(name, false, ignoreCase)
                               ?? Type.GetType(name, false, ignoreCase);
                    },
                    false);
                if (resolved != null) return resolved;
            }
            catch
            {
            }

            return typeof(object);
        }

        internal MethodBase ResolveMethod(string declaringAqn, Type declaringType, string name, Type[] paramTypes, Type[] genericArgs)
        {
            var shortName = StripAssembly(declaringAqn);
            if (_methodOverrides.TryGetValue(shortName + "::" + name, out var overridden) ||
                _methodOverrides.TryGetValue(declaringAqn + "::" + name, out overridden))
                return overridden;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            try
            {
                if (name == ".ctor")
                    return declaringType.GetConstructor(flags, null, paramTypes, null)
                           ?? declaringType.GetConstructors(flags).FirstOrDefault(c => c.GetParameters().Select(p => p.ParameterType).SequenceEqual(paramTypes));

                var methods = declaringType.GetMethods(flags).Where(m => m.Name == name).ToArray();
                if (genericArgs != null && genericArgs.Length > 0)
                {
                    foreach (var m in methods.Where(m => m.IsGenericMethodDefinition && m.GetGenericArguments().Length == genericArgs.Length))
                    {
                        try
                        {
                            var closed = m.MakeGenericMethod(genericArgs);
                            if (closed.GetParameters().Select(p => p.ParameterType).SequenceEqual(paramTypes))
                                return closed;
                        }
                        catch { }
                    }
                }
                else
                {
                    var match = methods.FirstOrDefault(m => !m.IsGenericMethod && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(paramTypes));
                    if (match != null) return match;
                }
            }
            catch
            {
            }
            return null;
        }

        internal FieldInfo ResolveField(string declaringAqn, Type declaringType, string name)
        {
            var shortName = StripAssembly(declaringAqn);
            if (_fieldOverrides.TryGetValue(shortName + "::" + name, out var overridden) ||
                _fieldOverrides.TryGetValue(declaringAqn + "::" + name, out overridden))
                return overridden;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            return declaringType.GetField(name, flags);
        }

        private static string StripAssembly(string aqn)
        {
            var depth = 0;
            for (var i = 0; i < aqn.Length; i++)
            {
                if (aqn[i] == '[') depth++;
                else if (aqn[i] == ']') depth--;
                else if (aqn[i] == ',' && depth == 0) return aqn.Substring(0, i).Trim();
            }
            return aqn;
        }
    }

    internal sealed class DefaultWrappersManager : WrappersManager
    {
        public Delegate CreateDelegate(Type type, int id, object anon) =>
            throw new NotSupportedException("Delegate wrapper creation is not configured in offline harness for " + type.FullName);

        public AnonymousStorey CreateBridge(int fieldNum, int[] fieldTypes, int typeIndex, int[] vTable, int[] slots, VirtualMachine virtualMachine) =>
            new AnonymousStorey(fieldNum, fieldTypes, typeIndex, vTable, virtualMachine);

        public object CreateWrapper(int id) => null;
        public object InitWrapperArray(int len) => new object[len];
    }

    public unsafe sealed class RuntimeVmSession : IDisposable
    {
        private readonly IntPtr _tablePtr;
        private readonly IntPtr[] _methodPtrs;
        private readonly VirtualMachine _vm;
        private readonly Dictionary<string, int> _fixesByName = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly string[] _internStrings;
        private readonly Dictionary<int, HashSet<string>> _stringsByMethod = new Dictionary<int, HashSet<string>>();
        private readonly VmProbeSnapshot _probe = new VmProbeSnapshot();
        private readonly int _maxTraceEntries;
        private bool _disposed;

        private RuntimeVmSession(
            IntPtr tablePtr,
            IntPtr[] methodPtrs,
            VirtualMachine vm,
            string[] internStrings,
            int maxTraceEntries)
        {
            _tablePtr = tablePtr;
            _methodPtrs = methodPtrs;
            _vm = vm;
            _internStrings = internStrings;
            _maxTraceEntries = maxTraceEntries;
        }

        public static RuntimeVmSession LoadFromIrJson(string irJson, RuntimeHostBindings bindings = null, int maxTraceEntries = 256)
        {
            bindings ??= new RuntimeHostBindings();
            using var doc = JsonDocument.Parse(irJson);
            var root = doc.RootElement;

            var externTypeAqns = root.GetProperty("externTypes").EnumerateArray().Select(x => x.GetString()).ToArray();
            var types = externTypeAqns.Select(bindings.ResolveType).ToArray();
            var strings = root.GetProperty("internStrings").EnumerateArray().Select(x => x.GetString()).ToArray();
            var methodsElem = root.GetProperty("methods");
            var methodCount = methodsElem.GetArrayLength();

            var tablePtr = Marshal.AllocHGlobal(Math.Max(1, methodCount) * IntPtr.Size);
            var unmanagedTable = (Instruction**)tablePtr.ToPointer();
            var methodPtrs = new IntPtr[methodCount];
            var handlers = new ExceptionHandler[methodCount][];
            var stringsByMethod = new Dictionary<int, HashSet<string>>();

            try
            {
                foreach (var m in methodsElem.EnumerateArray())
                {
                    var id = m.GetProperty("id").GetInt32();
                    var codeArr = m.GetProperty("code").EnumerateArray().Select(ins =>
                    {
                        var opStr = ins.GetProperty("op").GetString();
                        var code = opStr.StartsWith("code#", StringComparison.Ordinal)
                            ? (Code)int.Parse(opStr.Substring(5))
                            : (Code)Enum.Parse(typeof(Code), opStr);
                        return new Instruction { Code = code, Operand = ins.GetProperty("operand").GetInt32() };
                    }).ToArray();

                    if (codeArr.Length > 0)
                    {
                        var buf = Marshal.AllocHGlobal(codeArr.Length * sizeof(Instruction));
                        methodPtrs[id] = buf;
                        var dst = (Instruction*)buf.ToPointer();
                        var refs = new HashSet<string>(StringComparer.Ordinal);
                        for (var i = 0; i < codeArr.Length; i++)
                        {
                            dst[i] = codeArr[i];
                            if (codeArr[i].Code == Code.Ldstr && codeArr[i].Operand >= 0 && codeArr[i].Operand < strings.Length)
                                refs.Add(strings[codeArr[i].Operand]);
                        }
                        unmanagedTable[id] = dst;
                        stringsByMethod[id] = refs;
                    }
                    else
                    {
                        unmanagedTable[id] = null;
                    }

                    handlers[id] = m.GetProperty("handlers").EnumerateArray().Select(h => new ExceptionHandler
                    {
                        HandlerType = (ExceptionHandlerType)h.GetProperty("handlerType").GetInt32(),
                        CatchType = h.GetProperty("catchTypeId").GetInt32() < 0 ? null : types[h.GetProperty("catchTypeId").GetInt32()],
                        TryStart = h.GetProperty("tryStart").GetInt32(),
                        TryEnd = h.GetProperty("tryEnd").GetInt32(),
                        HandlerStart = h.GetProperty("handlerStart").GetInt32(),
                        HandlerEnd = h.GetProperty("handlerEnd").GetInt32(),
                    }).ToArray();
                }
            }
            catch
            {
                foreach (var ptr in methodPtrs)
                    if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
                Marshal.FreeHGlobal(tablePtr);
                throw;
            }

            var externMethods = root.GetProperty("externMethods").EnumerateArray().Select(em =>
            {
                var declId = em.GetProperty("declaringTypeId").GetInt32();
                var declAqn = externTypeAqns[declId];
                var declType = types[declId];
                var name = em.GetProperty("name").GetString();
                var genArgs = em.GetProperty("genericArgTypeIds").EnumerateArray().Select(x => types[x.GetInt32()]).ToArray();
                var paramTypes = em.GetProperty("params").EnumerateArray().Select(p =>
                {
                    var tid = p.GetProperty("typeId").GetInt32();
                    return tid < 0 ? typeof(object) : types[tid];
                }).ToArray();
                return bindings.ResolveMethod(declAqn, declType, name, paramTypes, genArgs);
            }).ToArray();

            var fields = root.GetProperty("fields").EnumerateArray().Select(f =>
            {
                var declId = f.GetProperty("declaringTypeId").GetInt32();
                var isNew = f.GetProperty("isNew").GetBoolean();
                if (isNew) return (FieldInfo)null;
                return bindings.ResolveField(externTypeAqns[declId], types[declId], f.GetProperty("name").GetString());
            }).ToArray();

            var staticFieldTypes = root.GetProperty("staticFields").EnumerateArray().Select(sf => types[sf.GetProperty("fieldTypeId").GetInt32()]).ToArray();
            var cctors = root.GetProperty("staticFields").EnumerateArray().Select(sf => sf.GetProperty("cctorId").GetInt32()).ToArray();
            var storeys = root.GetProperty("anonStoreys").EnumerateArray().Select(a => new AnonymousStoreyInfo
            {
                FieldNum = a.GetProperty("fieldTypes").GetArrayLength(),
                FieldTypes = a.GetProperty("fieldTypes").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                CtorId = a.GetProperty("ctorId").GetInt32(),
                CtorParamNum = a.GetProperty("ctorParamNum").GetInt32(),
                VTable = a.GetProperty("vTable").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
            }).ToArray();

            var vm = new VirtualMachine(unmanagedTable, () => { });
            vm.ExternTypes = types;
            vm.ExternMethods = externMethods;
            vm.InternStrings = strings;
            vm.ExceptionHandlers = handlers;
            vm.FieldInfos = fields;
            vm.StaticFieldTypes = staticFieldTypes;
            vm.Cctors = cctors;
            vm.AnonymousStoreyInfos = storeys;
            vm.WrappersManager = new DefaultWrappersManager();

            var session = new RuntimeVmSession(tablePtr, methodPtrs, vm, strings, maxTraceEntries);
            foreach (var kv in stringsByMethod) session._stringsByMethod[kv.Key] = kv.Value;

            foreach (var fx in root.GetProperty("fixList").EnumerateArray())
            {
                var mid = fx.GetProperty("methodId").GetInt32();
                var m = fx.GetProperty("method");
                var decl = externTypeAqns[m.GetProperty("declaringTypeId").GetInt32()];
                var name = m.GetProperty("name").GetString();
                var comma = decl.IndexOf(',');
                var shortDecl = comma >= 0 ? decl.Substring(0, comma) : decl;
                session._fixesByName[shortDecl + "::" + name] = mid;
                if (!session._fixesByName.ContainsKey(name))
                    session._fixesByName[name] = mid;
            }

            return session;
        }

        public int FindMethodByFixName(string nameOrQualified)
        {
            if (_fixesByName.TryGetValue(nameOrQualified, out var id))
                return id;
            var matches = _fixesByName.Where(kv => kv.Key.Contains(nameOrQualified, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Value).Distinct().ToArray();
            if (matches.Length == 1) return matches[0];
            throw new InvalidOperationException($"Fix method '{nameOrQualified}' matched {matches.Length} methods.");
        }

        public int FindMethodByString(string literal)
        {
            var matches = _stringsByMethod.Where(kv => kv.Value.Contains(literal)).Select(kv => kv.Key).ToArray();
            if (matches.Length == 1) return matches[0];
            throw new InvalidOperationException($"String literal '{literal}' matched {matches.Length} methods.");
        }

        public object GetStaticField(int slot) => _vm.staticFields[slot];
        public void SetStaticField(int slot, object value) => _vm.staticFields[slot] = value;

        public object Invoke(int methodId, string returnKind, object[] args)
        {
            ThrowIfDisposed();
            args ??= Array.Empty<object>();
            VmObserver.Begin(_probe, _maxTraceEntries);
            try
            {
                var call = Call.Begin();
                foreach (var arg in args)
                {
                    switch (arg)
                    {
                        case int v: call.PushInt32(v); break;
                        case long v: call.PushInt64(v); break;
                        case float v: call.PushSingle(v); break;
                        case double v: call.PushDouble(v); break;
                        case bool v: call.PushBoolean(v); break;
                        default: call.PushObject(arg); break;
                    }
                }
                _vm.Execute(methodId, ref call, args.Length);
                return returnKind switch
                {
                    "void" => null,
                    "int32" => call.GetInt32(),
                    "int64" => call.GetInt64(),
                    "single" => call.GetSingle(),
                    "double" => call.GetDouble(),
                    "boolean" => call.GetBoolean(),
                    _ => call.GetObject(),
                };
            }
            finally
            {
                VmObserver.End();
                GC.KeepAlive(_vm);
            }
        }

        public string GetProbeJson() => JsonSerializer.Serialize(_probe);

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RuntimeVmSession));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var ptr in _methodPtrs)
                if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
            if (_tablePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(_tablePtr);
        }
    }
}
