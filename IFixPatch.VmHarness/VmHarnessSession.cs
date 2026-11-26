using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using IFixPatch.Core;
using IFixPatch.Core.IR;

namespace IFixPatch.VmHarness;

public sealed class VmProbeSnapshot
{
    public long Steps { get; set; }
    public int LastMethodId { get; set; } = -1;
    public int LastPc { get; set; } = -1;
    public string LastOpCode { get; set; } = "";
    public int LastOperand { get; set; }
    public int PeakStackDepth { get; set; }
    public List<string> MissingExterns { get; set; } = [];
    public List<int> NullStaticValueSlots { get; set; } = [];
    public List<string> CallTrace { get; set; } = [];
}

public sealed class VmHostBindings
{
    public Dictionary<string, Type> TypeOverrides { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string DeclaringType, string MethodName), MethodBase> MethodOverrides { get; } = [];
    public Dictionary<(string DeclaringType, string FieldName), FieldInfo> FieldOverrides { get; } = [];
    public List<Assembly> SearchAssemblies { get; } = [];

    public VmHostBindings MapType(string aqnOrFullName, Type target)
    {
        TypeOverrides[aqnOrFullName] = target;
        return this;
    }

    public VmHostBindings MapMethod(string declaringTypeName, string methodName, MethodBase target)
    {
        MethodOverrides[(declaringTypeName, methodName)] = target;
        return this;
    }

    public VmHostBindings MapField(string declaringTypeName, string fieldName, FieldInfo target)
    {
        FieldOverrides[(declaringTypeName, fieldName)] = target;
        return this;
    }

    public VmHostBindings AddAssembly(Assembly assembly)
    {
        if (!SearchAssemblies.Contains(assembly)) SearchAssemblies.Add(assembly);
        return this;
    }
}

/// <summary>
/// Collectible in-process session that loads a built IFixPatch.VmHarness.Runtime.dll,
/// replays any PatchFile or PatchDocument inside the real upstream InjectFix VirtualMachine,
/// and exposes read-only probe metrics (steps, peak stack, null static value slots, missing externs, call trace).
/// </summary>
public sealed class VmHarnessSession : IDisposable
{
    private readonly AssemblyLoadContext _alc;
    private readonly object _runtimeSession;
    private readonly MethodInfo _invokeMethod;
    private readonly MethodInfo _findByFixMethod;
    private readonly MethodInfo _findByStringMethod;
    private readonly MethodInfo _getStaticMethod;
    private readonly MethodInfo _setStaticMethod;
    private readonly MethodInfo _getProbeJsonMethod;
    private bool _disposed;

    private VmHarnessSession(AssemblyLoadContext alc, object runtimeSession, Type sessionType)
    {
        _alc = alc;
        _runtimeSession = runtimeSession;
        _invokeMethod = sessionType.GetMethod("Invoke")!;
        _findByFixMethod = sessionType.GetMethod("FindMethodByFixName")!;
        _findByStringMethod = sessionType.GetMethod("FindMethodByString")!;
        _getStaticMethod = sessionType.GetMethod("GetStaticField")!;
        _setStaticMethod = sessionType.GetMethod("SetStaticField")!;
        _getProbeJsonMethod = sessionType.GetMethod("GetProbeJson")!;
    }

    public static VmHarnessSession Open(
        string runtimeAssemblyPath,
        PatchFile patch,
        OpCodeMap map,
        VmHostBindings? bindings = null,
        int maxTraceEntries = 256) =>
        Open(runtimeAssemblyPath, PatchDocument.FromPatchFile(patch, map), bindings, maxTraceEntries);

    public static VmHarnessSession Open(
        string runtimeAssemblyPath,
        PatchDocument document,
        VmHostBindings? bindings = null,
        int maxTraceEntries = 256)
    {
        var fullDll = Path.GetFullPath(runtimeAssemblyPath);
        if (!File.Exists(fullDll))
            throw new FileNotFoundException("VmHarness runtime assembly does not exist.", fullDll);

        var alc = new AssemblyLoadContext("IFixVmHarness-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var asm = alc.LoadFromAssemblyPath(fullDll);
            var bindingsType = asm.GetType("IFixPatch.VmHarness.Runtime.RuntimeHostBindings", throwOnError: true)!;
            var sessionType = asm.GetType("IFixPatch.VmHarness.Runtime.RuntimeVmSession", throwOnError: true)!;
            var runtimeBindings = Activator.CreateInstance(bindingsType)!;

            if (bindings is not null)
            {
                var mapType = bindingsType.GetMethod("MapType")!;
                var mapMethod = bindingsType.GetMethod("MapMethod")!;
                var mapField = bindingsType.GetMethod("MapField")!;
                var addAsm = bindingsType.GetMethod("AddAssembly")!;

                foreach (var (k, v) in bindings.TypeOverrides) mapType.Invoke(runtimeBindings, [k, v]);
                foreach (var ((decl, name), m) in bindings.MethodOverrides) mapMethod.Invoke(runtimeBindings, [decl, name, m]);
                foreach (var ((decl, name), f) in bindings.FieldOverrides) mapField.Invoke(runtimeBindings, [decl, name, f]);
                foreach (var a in bindings.SearchAssemblies) addAsm.Invoke(runtimeBindings, [a]);
            }

            var loadMethod = sessionType.GetMethod("LoadFromIrJson", BindingFlags.Public | BindingFlags.Static)!;
            var runtimeSession = loadMethod.Invoke(null, [document.ToJson(), runtimeBindings, maxTraceEntries])!;
            return new VmHarnessSession(alc, runtimeSession, sessionType);
        }
        catch
        {
            alc.Unload();
            throw;
        }
    }

    public int FindMethodByFixName(string nameOrQualified) =>
        (int)UnwrapInvoke(() => _findByFixMethod.Invoke(_runtimeSession, [nameOrQualified]))!;

    public int FindMethodByString(string literal) =>
        (int)UnwrapInvoke(() => _findByStringMethod.Invoke(_runtimeSession, [literal]))!;

    public object? GetStaticField(int slot) =>
        UnwrapInvoke(() => _getStaticMethod.Invoke(_runtimeSession, [slot]));

    public void SetStaticField(int slot, object? value) =>
        UnwrapInvoke(() => _setStaticMethod.Invoke(_runtimeSession, [slot, value]));

    public void InvokeVoid(int methodId, params object?[] args) =>
        UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "void", args]));

    public int InvokeInt32(int methodId, params object?[] args) =>
        (int)UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "int32", args]))!;

    public long InvokeInt64(int methodId, params object?[] args) =>
        (long)UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "int64", args]))!;

    public bool InvokeBoolean(int methodId, params object?[] args) =>
        (bool)UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "boolean", args]))!;

    public double InvokeDouble(int methodId, params object?[] args) =>
        (double)UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "double", args]))!;

    public object? InvokeObject(int methodId, params object?[] args) =>
        UnwrapInvoke(() => _invokeMethod.Invoke(_runtimeSession, [methodId, "object", args]));

    public VmProbeSnapshot GetProbeSnapshot()
    {
        var json = (string)UnwrapInvoke(() => _getProbeJsonMethod.Invoke(_runtimeSession, null))!;
        return JsonSerializer.Deserialize<VmProbeSnapshot>(json) ?? new VmProbeSnapshot();
    }

    private static object? UnwrapInvoke(Func<object?> call)
    {
        try { return call(); }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { (_runtimeSession as IDisposable)?.Dispose(); }
        finally { _alc.Unload(); }
    }
}
