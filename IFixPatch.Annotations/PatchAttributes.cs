using System;

namespace IFixPatch.Annotations;

/// <summary>
/// Marks a static implementation method as replacing a target method in the host assembly.
/// Compile-only metadata: read by IFixPatch.Build and never emitted into the grafted assembly or patch binary.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class PatchTargetAttribute : Attribute
{
    /// <summary>Binds by exact Cecil method signature (e.g. "System.Void Example.Foo::Bar(System.Int32)").</summary>
    public PatchTargetAttribute(string signature)
    {
        Signature = signature;
    }

    /// <summary>Binds by declaring type and method name (compile-time checked via <c>typeof</c>/<c>nameof</c>).</summary>
    public PatchTargetAttribute(Type declaringType, string methodName)
    {
        DeclaringType = declaringType;
        MethodName = methodName;
    }

    public string? Signature { get; }
    public Type? DeclaringType { get; }
    public string? MethodName { get; }

    /// <summary>
    /// Optional parameter types to disambiguate overloaded target methods.
    /// When omitted, parameter types are inferred from the implementation method's signature.
    /// </summary>
    public Type[]? ParameterTypes { get; set; }

    /// <summary>Optional native IFix IDMAP slot assertion; build fails if the resolved slot differs.</summary>
    public int ExpectedSlot { get; set; } = -1;

    /// <summary>
    /// When true in the primary patch assembly, replaces any non-override bindings for the same target
    /// (whether declared in the same assembly or inherited from a referenced patch assembly).
    /// </summary>
    public bool Override { get; set; }
}

/// <summary>
/// Assembly-level explicit binding from a target method directly to a static implementation method
/// without modifying the implementation's source file or adding a forwarding wrapper.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class PatchBindAttribute : Attribute
{
    /// <summary>Binds target Cecil signature directly to implementation Cecil signature.</summary>
    public PatchBindAttribute(string targetSignature, string implementationSignature)
    {
        TargetSignature = targetSignature;
        ImplementationSignature = implementationSignature;
    }

    /// <summary>Binds target <c>(Type, methodName)</c> directly to implementation <c>(Type, methodName)</c>.</summary>
    public PatchBindAttribute(
        Type targetDeclaringType,
        string targetMethodName,
        Type implementationDeclaringType,
        string implementationMethodName)
    {
        TargetDeclaringType = targetDeclaringType;
        TargetMethodName = targetMethodName;
        ImplementationDeclaringType = implementationDeclaringType;
        ImplementationMethodName = implementationMethodName;
    }

    /// <summary>Binds target Cecil signature (e.g. indexer setter or .ctor) directly to implementation <c>(Type, methodName)</c>.</summary>
    public PatchBindAttribute(
        string targetSignature,
        Type implementationDeclaringType,
        string implementationMethodName)
    {
        TargetSignature = targetSignature;
        ImplementationDeclaringType = implementationDeclaringType;
        ImplementationMethodName = implementationMethodName;
    }

    public string? TargetSignature { get; }
    public Type? TargetDeclaringType { get; }
    public string? TargetMethodName { get; }
    public string? ImplementationSignature { get; }
    public Type? ImplementationDeclaringType { get; }
    public string? ImplementationMethodName { get; }

    /// <summary>Optional parameter types to disambiguate overloaded target methods.</summary>
    public Type[]? ParameterTypes { get; set; }

    /// <summary>Optional native IFix IDMAP slot assertion; build fails if the resolved slot differs.</summary>
    public int ExpectedSlot { get; set; } = -1;

    /// <summary>
    /// When true, replaces any non-override bindings for the same target
    /// (whether declared in the same assembly or inherited from a referenced patch assembly).
    /// </summary>
    public bool Override { get; set; }
}

/// <summary>
/// Binds an implementation-owned class to an existing target class so its new members become VM additions
/// (equivalent to <c>typeBindings</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PatchExtensionAttribute : Attribute
{
    public PatchExtensionAttribute(Type targetType)
    {
        TargetType = targetType;
    }

    public PatchExtensionAttribute(string targetTypeName)
    {
        TargetTypeName = targetTypeName;
    }

    public Type? TargetType { get; }
    public string? TargetTypeName { get; }
}

/// <summary>
/// Excludes non-override bindings for a target method (whether declared in the same assembly
/// or inherited from a referenced patch assembly).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class PatchExcludeAttribute : Attribute
{
    public PatchExcludeAttribute(string signature)
    {
        Signature = signature;
    }

    public PatchExcludeAttribute(Type declaringType, string methodName)
    {
        DeclaringType = declaringType;
        MethodName = methodName;
    }

    public string? Signature { get; }
    public Type? DeclaringType { get; }
    public string? MethodName { get; }
    public Type[]? ParameterTypes { get; set; }
}
