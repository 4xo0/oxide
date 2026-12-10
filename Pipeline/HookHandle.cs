using System;
using System.Reflection;

namespace Oxide.Pipeline;

public enum HookKind
{
    Prefix,
    Postfix,
    Finalizer,
    Detour,
}

public sealed class HookHandle : IDisposable
{
    private readonly Action onDispose;
    private bool disposed;

    public MethodBase TargetMethod { get; }
    public HookKind Kind { get; }
    public int Priority { get; }
    public string OwnerId { get; }
    public bool IsActive => !disposed;

    internal HookHandle(MethodBase targetMethod, HookKind kind, int priority, string ownerId, Action onDispose)
    {
        TargetMethod = targetMethod;
        Kind = kind;
        Priority = priority;
        OwnerId = ownerId;
        this.onDispose = onDispose;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        onDispose();
    }
}
