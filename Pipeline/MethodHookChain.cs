using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Oxide.Detours;

namespace Oxide.Pipeline;

internal sealed class MethodHookEntry
{
    public readonly long Id;
    public readonly HookKind Kind;
    public readonly int Priority;
    public readonly string OwnerId;
    public readonly MethodInfo Handler;
    public readonly object? DelegateTarget;
    public readonly Delegate? OriginalDelegate;

    public MethodHookEntry(
        long id,
        HookKind kind,
        int priority,
        string ownerId,
        MethodInfo handler,
        object? delegateTarget,
        Delegate? originalDelegate)
    {
        Id = id;
        Kind = kind;
        Priority = priority;
        OwnerId = ownerId;
        Handler = handler;
        DelegateTarget = delegateTarget;
        OriginalDelegate = originalDelegate;
    }
}

internal sealed class MethodHookChain
{
    private static readonly object RegistrySync = new();
    private static readonly Dictionary<MethodBase, MethodHookChain> Chains = new();
    private static long nextEntryId;

    private readonly object sync = new();
    private readonly MethodBase target;
    private readonly List<MethodHookEntry> entries = new();
    private OxideDetour? detour;
    private CompiledDispatcher? activeDispatcher;

    private MethodHookChain(MethodBase target) => this.target = target;

    public static HookHandle Add(
        MethodBase target,
        HookKind kind,
        MethodInfo handler,
        object? delegateTarget,
        Delegate? originalDelegate,
        int priority,
        string ownerId)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(handler);

        MethodHookChain chain;
        lock (RegistrySync)
        {
            if (!Chains.TryGetValue(target, out chain!))
            {
                chain = new MethodHookChain(target);
                Chains[target] = chain;
            }
        }

        long id = Interlocked.Increment(ref nextEntryId);
        chain.AddEntry(new MethodHookEntry(id, kind, priority, ownerId, handler, delegateTarget, originalDelegate));
        return new HookHandle(target, kind, priority, ownerId, () => chain.RemoveEntry(id));
    }

    public static void RemoveByOwner(string ownerId)
    {
        List<MethodHookChain> snapshot;
        lock (RegistrySync)
            snapshot = Chains.Values.ToList();

        foreach (var chain in snapshot)
            chain.RemoveOwnerEntries(ownerId);
    }

    private void AddEntry(MethodHookEntry entry)
    {
        lock (sync)
        {
            entries.Add(entry);
            RebuildNoLock();
        }
    }

    private void RemoveEntry(long entryId)
    {
        bool empty = false;
        lock (sync)
        {
            int idx = entries.FindIndex(e => e.Id == entryId);
            if (idx < 0)
                return;

            entries.RemoveAt(idx);
            empty = TearDownOrRebuildNoLock();
        }

        if (empty)
            PruneChainIfEmpty();
    }

    private void RemoveOwnerEntries(string ownerId)
    {
        bool empty = false;
        lock (sync)
        {
            if (entries.RemoveAll(e => string.Equals(e.OwnerId, ownerId, StringComparison.Ordinal)) == 0)
                return;

            empty = TearDownOrRebuildNoLock();
        }

        if (empty)
            PruneChainIfEmpty();
    }

    private bool TearDownOrRebuildNoLock()
    {
        if (entries.Count == 0)
        {
            detour?.Dispose();
            detour = null;
            activeDispatcher = null;
            return true;
        }

        RebuildNoLock();
        return false;
    }

    private void PruneChainIfEmpty()
    {
        lock (RegistrySync)
        {
            lock (sync)
            {
                if (entries.Count == 0 && Chains.TryGetValue(target, out var cur) && ReferenceEquals(cur, this))
                    Chains.Remove(target);
            }
        }
    }

    private void RebuildNoLock()
    {
        var prefixes = Ordered(HookKind.Prefix);
        var postfixes = Ordered(HookKind.Postfix);
        var finalizers = Ordered(HookKind.Finalizer);
        var detours = Ordered(HookKind.Detour);

        if (detour is null)
        {
            var created = OxideDetour.CreateNativeSelfTrampoline(target);
            try
            {
                var compiled = DynamicTrampolineEmitter.CompileChain(
                    target, created.OriginalEntrypoint, prefixes, postfixes, finalizers, detours);
                created.SwapHandler(compiled.Entrypoint, compiled);
                detour = created;
                activeDispatcher = compiled;
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }
        else
        {
            var compiled = DynamicTrampolineEmitter.CompileChain(
                target, detour.OriginalEntrypoint, prefixes, postfixes, finalizers, detours);
            detour.SwapHandler(compiled.Entrypoint, compiled);
            activeDispatcher = compiled;
        }
    }

    private List<MethodHookEntry> Ordered(HookKind kind) =>
        entries.Where(e => e.Kind == kind)
               .OrderByDescending(e => e.Priority)
               .ThenBy(e => e.Id)
               .ToList();
}
