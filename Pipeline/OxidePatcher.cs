using System;
using System.Collections.Generic;
using System.Reflection;
using Oxide.Detours;

namespace Oxide.Pipeline;

public sealed class OxidePatcher : IDisposable
{
    private readonly List<IDisposable> handles = new();
    private readonly object sync = new();
    private bool disposed;

    public string Id { get; }

    public OxidePatcher(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
    }

    public HookHandle Prefix(MethodBase target, MethodInfo prefix, int priority = HookPriority.Normal) =>
        Add(target, HookKind.Prefix, prefix, null, null, priority);

    public HookHandle Prefix(MethodBase target, Delegate prefix, int priority = HookPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return Add(target, HookKind.Prefix, prefix.Method, prefix.Target, prefix, priority);
    }

    public HookHandle Postfix(MethodBase target, MethodInfo postfix, int priority = HookPriority.Normal) =>
        Add(target, HookKind.Postfix, postfix, null, null, priority);

    public HookHandle Postfix(MethodBase target, Delegate postfix, int priority = HookPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(postfix);
        return Add(target, HookKind.Postfix, postfix.Method, postfix.Target, postfix, priority);
    }

    public HookHandle Finalizer(MethodBase target, MethodInfo finalizer, int priority = HookPriority.Normal) =>
        Add(target, HookKind.Finalizer, finalizer, null, null, priority);

    public HookHandle Finalizer(MethodBase target, Delegate finalizer, int priority = HookPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(finalizer);
        return Add(target, HookKind.Finalizer, finalizer.Method, finalizer.Target, finalizer, priority);
    }

    public HookHandle Detour(MethodBase target, MethodInfo wrapper, int priority = HookPriority.Normal) =>
        Add(target, HookKind.Detour, wrapper, null, null, priority);

    public HookHandle Detour(MethodBase target, Delegate wrapper, int priority = HookPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(wrapper);
        return Add(target, HookKind.Detour, wrapper.Method, wrapper.Target, wrapper, priority);
    }

    public NativeFunctionDetour NativeDetour(string moduleName, string exportName, IntPtr replacement)
    {
        var d = NativeFunctionDetour.CreateFromExport(moduleName, exportName, replacement);
        Track(d);
        return d;
    }

    public void PatchAll(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (Type type in assembly.GetTypes())
            PatchClass(type);
    }

    public void PatchClass(Type patchType)
    {
        ArgumentNullException.ThrowIfNull(patchType);
        var classPatch = patchType.GetCustomAttribute<OxidePatchAttribute>();

        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (MethodInfo method in patchType.GetMethods(flags))
        {
            if (method.GetCustomAttribute<OxidePrefixAttribute>() is { } pre)
                Prefix(ResolveTarget(pre.TargetType ?? classPatch?.TargetType, pre.MethodName ?? classPatch?.MethodName, pre.ArgumentTypes ?? classPatch?.ArgumentTypes, method), method, pre.Priority);
            if (method.GetCustomAttribute<OxidePostfixAttribute>() is { } post)
                Postfix(ResolveTarget(post.TargetType ?? classPatch?.TargetType, post.MethodName ?? classPatch?.MethodName, post.ArgumentTypes ?? classPatch?.ArgumentTypes, method), method, post.Priority);
            if (method.GetCustomAttribute<OxideFinalizerAttribute>() is { } fin)
                Finalizer(ResolveTarget(fin.TargetType ?? classPatch?.TargetType, fin.MethodName ?? classPatch?.MethodName, fin.ArgumentTypes ?? classPatch?.ArgumentTypes, method), method, fin.Priority);
            if (method.GetCustomAttribute<OxideDetourAttribute>() is { } det)
                Detour(ResolveTarget(det.TargetType ?? classPatch?.TargetType, det.MethodName ?? classPatch?.MethodName, det.ArgumentTypes ?? classPatch?.ArgumentTypes, method), method, det.Priority);
        }
    }

    public void UnpatchAll()
    {
        List<IDisposable> copy;
        lock (sync)
        {
            copy = new List<IDisposable>(handles);
            handles.Clear();
        }

        for (int i = copy.Count - 1; i >= 0; i--)
            copy[i].Dispose();

        MethodHookChain.RemoveByOwner(Id);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        UnpatchAll();
    }

    private HookHandle Add(MethodBase target, HookKind kind, MethodInfo handler, object? targetObj, Delegate? origDel, int priority)
    {
        var handle = MethodHookChain.Add(target, kind, handler, targetObj, origDel, priority, Id);
        Track(handle);
        return handle;
    }

    private void Track(IDisposable handle)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            handles.Add(handle);
        }
    }

    private static MethodBase ResolveTarget(Type? targetType, string? methodName, Type[]? argTypes, MethodInfo hookMethod)
    {
        if (targetType is null || string.IsNullOrEmpty(methodName))
            throw new InvalidOperationException($"Hook {hookMethod.DeclaringType?.Name}.{hookMethod.Name} is missing target type or method name.");

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        if (methodName == ".ctor")
        {
            ConstructorInfo? ctor = argTypes is not null
                ? targetType.GetConstructor(all, null, argTypes, null)
                : targetType.GetConstructors(all) is [var single] ? single : null;
            return ctor ?? throw new MissingMethodException(targetType.FullName, ".ctor");
        }

        MethodInfo? found = argTypes is not null
            ? targetType.GetMethod(methodName, all, null, argTypes, null)
            : targetType.GetMethod(methodName, all);

        return found ?? throw new MissingMethodException(targetType.FullName, methodName);
    }
}
