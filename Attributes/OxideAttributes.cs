using System;
using Oxide.Pipeline;

namespace Oxide;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class OxidePatchAttribute : Attribute
{
    public Type TargetType { get; }
    public string? MethodName { get; }
    public Type[]? ArgumentTypes { get; set; }

    public OxidePatchAttribute(Type targetType, string? methodName = null)
    {
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        MethodName = methodName;
    }
}

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OxidePrefixAttribute : Attribute
{
    public Type? TargetType { get; }
    public string? MethodName { get; }
    public int Priority { get; set; } = HookPriority.Normal;
    public Type[]? ArgumentTypes { get; set; }

    public OxidePrefixAttribute() { }

    public OxidePrefixAttribute(Type targetType, string methodName)
    {
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        MethodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
    }
}

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OxidePostfixAttribute : Attribute
{
    public Type? TargetType { get; }
    public string? MethodName { get; }
    public int Priority { get; set; } = HookPriority.Normal;
    public Type[]? ArgumentTypes { get; set; }

    public OxidePostfixAttribute() { }

    public OxidePostfixAttribute(Type targetType, string methodName)
    {
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        MethodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
    }
}

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OxideFinalizerAttribute : Attribute
{
    public Type? TargetType { get; }
    public string? MethodName { get; }
    public int Priority { get; set; } = HookPriority.Normal;
    public Type[]? ArgumentTypes { get; set; }

    public OxideFinalizerAttribute() { }

    public OxideFinalizerAttribute(Type targetType, string methodName)
    {
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        MethodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
    }
}

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class OxideDetourAttribute : Attribute
{
    public Type? TargetType { get; }
    public string? MethodName { get; }
    public int Priority { get; set; } = HookPriority.Normal;
    public Type[]? ArgumentTypes { get; set; }

    public OxideDetourAttribute() { }

    public OxideDetourAttribute(Type targetType, string methodName)
    {
        TargetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
        MethodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
    }
}
