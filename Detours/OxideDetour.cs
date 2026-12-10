using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Oxide.Diagnostics;
using Oxide.Pipeline;

namespace Oxide.Detours;

public sealed class OxideDetour : IDisposable
{
    private static readonly object GlobalSync = new();
    private static readonly HashSet<IntPtr> GlobalPatchedCode = new();

    private readonly object sync = new();
    private readonly List<X64NativeDetour> codePatches = new();
    private readonly HashSet<IntPtr> patchedCode = new();
    private readonly EntrypointCellPatch? cellPatch;
    private readonly X64NativeDetour? primary;
    private readonly IntPtr fallbackOriginalEntrypoint;
    private readonly IntPtr stableEntrypoint;
    private IntPtr handler;
    private object? replacementRoot;
    private bool disposed;

    public IntPtr OriginalEntrypoint => primary?.OriginalEntrypoint ?? fallbackOriginalEntrypoint;
    public bool UsesNearJump => primary?.UsesNearJump ?? false;
    public int PatchSize => primary?.PatchSize ?? 0;
    public MethodBase TargetMethod { get; }

    public int CodeVersions
    {
        get { lock (sync) return codePatches.Count; }
    }

    public int ReapplyCount { get; private set; }

    private OxideDetour(
        MethodBase targetMethod,
        object? replacementRoot,
        IntPtr stableEntrypoint,
        IntPtr handler,
        X64NativeDetour? primary,
        IntPtr fallbackOriginalEntrypoint,
        EntrypointCellPatch? cellPatch)
    {
        TargetMethod = targetMethod;
        this.replacementRoot = replacementRoot;
        this.stableEntrypoint = stableEntrypoint;
        this.handler = handler;
        this.primary = primary;
        this.fallbackOriginalEntrypoint = fallbackOriginalEntrypoint;
        this.cellPatch = cellPatch;

        if (primary is not null)
        {
            codePatches.Add(primary);
            patchedCode.Add(primary.Target);
        }

        DetourWatchdog.Register(this);
    }

    public static OxideDetour Create(MethodBase targetMethod, Delegate replacement)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        ArgumentNullException.ThrowIfNull(replacement);

        if (replacement.Target is not null || !replacement.Method.IsStatic)
            throw new InvalidOperationException($"handler for {Describe(targetMethod)} must be a static method");

        RuntimeHelpers.PrepareDelegate(replacement);
        Prepare(replacement.Method);

        IntPtr handler = replacement.Method.MethodHandle.GetFunctionPointer();
        if (handler == IntPtr.Zero)
            throw new InvalidOperationException($"handler for {Describe(targetMethod)} has a null entrypoint");

        return CreateCore(targetMethod, handler, replacement, selfTrampoline: false);
    }

    internal static OxideDetour CreateNative(MethodBase targetMethod, IntPtr handler, object? keepAliveRoot = null)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return CreateCore(targetMethod, handler, keepAliveRoot, selfTrampoline: false);
    }

    internal static OxideDetour CreateNativeSelfTrampoline(MethodBase targetMethod)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return CreateCore(targetMethod, IntPtr.Zero, null, selfTrampoline: true);
    }

    public TDelegate CreateOriginalDelegate<TDelegate>() where TDelegate : Delegate =>
        DynamicTrampolineEmitter.CreateOriginalInvoker<TDelegate>(TargetMethod, OriginalEntrypoint);

    internal void SwapHandler(IntPtr newHandler, object? newKeepAliveRoot)
    {
        if (newHandler == IntPtr.Zero)
            throw new ArgumentException("Handler pointer cannot be zero.", nameof(newHandler));

        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            replacementRoot = newKeepAliveRoot;
            Volatile.Write(ref handler, newHandler);

            cellPatch?.UpdateReplacement(newHandler);
            for (int i = 0; i < codePatches.Count; i++)
                codePatches[i].UpdateReplacement(newHandler);
        }
    }

    private static OxideDetour CreateCore(MethodBase targetMethod, IntPtr handler, object? replacementRoot, bool selfTrampoline)
    {
        InliningGuard.Disable(targetMethod);
        Prepare(targetMethod);

        IntPtr stableEntrypoint = targetMethod.MethodHandle.GetFunctionPointer();
        if (stableEntrypoint == IntPtr.Zero)
            throw new InvalidOperationException($"{Describe(targetMethod)} has a null entrypoint");

        if (!ClrEntrypoints.TryResolveCode(stableEntrypoint, IntPtr.Zero, out IntPtr code, out string? resolveError))
            throw new InvalidOperationException($"{Describe(targetMethod)}: {resolveError}");

        lock (GlobalSync)
        {
            if (!GlobalPatchedCode.Add(code))
                throw new InvalidOperationException($"{Describe(targetMethod)}: 0x{code.ToInt64():X} is already patched (use OxidePatcher for multiple hooks)");
        }

        try
        {
            bool hasCell = ClrEntrypoints.TryGetIndirectionCell(stableEntrypoint, out IntPtr cell);

            X64NativeDetour? primary;
            string? codeError;
            bool ok = selfTrampoline
                ? X64NativeDetour.TryCreateSelfTrampoline(code, out primary, out codeError)
                : X64NativeDetour.TryCreate(code, handler, out primary, out codeError);

            if (!ok)
            {
                // Tiny (<5 byte) Tier-1 methods with no alignment padding cannot take an inline jump;
                // fall back to patching the FixupPrecode/StubPrecode indirection cell directly.
                if (!hasCell)
                    throw new InvalidOperationException($"{Describe(targetMethod)}: {codeError}");

                lock (GlobalSync)
                    GlobalPatchedCode.Remove(code);
                primary = null;
            }

            IntPtr effectiveHandler = selfTrampoline ? (primary?.OriginalEntrypoint ?? code) : handler;

            EntrypointCellPatch? cellPatch = null;
            if (hasCell)
            {
                if (!EntrypointCellPatch.TryCreate(cell, effectiveHandler, out cellPatch, out string? cellError))
                {
                    primary?.Dispose();
                    throw new InvalidOperationException($"{Describe(targetMethod)}: {cellError}");
                }
            }

            var detour = new OxideDetour(targetMethod, replacementRoot, stableEntrypoint, effectiveHandler, primary, code, cellPatch);
            OxideLog.Write($"detoured {detour.Describe()}");
            return detour;
        }
        catch
        {
            lock (GlobalSync)
                GlobalPatchedCode.Remove(code);
            throw;
        }
    }

    public bool IsApplied
    {
        get
        {
            lock (sync)
                return IsAppliedNoLock();
        }
    }

    public void EnsureApplied()
    {
        lock (sync)
        {
            if (disposed)
                return;

            IntPtr activeHandler = Volatile.Read(ref handler);

            if (cellPatch is not null)
            {
                IntPtr current = cellPatch.CurrentValue;
                if (current != activeHandler)
                {
                    if (ClrEntrypoints.TryResolveCode(current, activeHandler, out IntPtr code, out _))
                        TrackCodeVersion(code, activeHandler);

                    if (cellPatch.EnsureApplied())
                        ReapplyCount++;
                }
            }
            else if (ClrEntrypoints.TryResolveCode(stableEntrypoint, activeHandler, out IntPtr code, out _))
            {
                TrackCodeVersion(code, activeHandler);
            }

            for (int i = 0; i < codePatches.Count; i++)
            {
                if (!codePatches[i].IsApplied && codePatches[i].EnsureApplied())
                    ReapplyCount++;
            }
        }
    }

    public string Describe()
    {
        lock (sync)
        {
            var sb = new StringBuilder();
            sb.Append(Describe(TargetMethod));
            sb.Append(" entry=0x").Append(stableEntrypoint.ToInt64().ToString("X"));
            sb.Append(" handler=0x").Append(Volatile.Read(ref handler).ToInt64().ToString("X"));
            sb.Append(primary is null ? " mode=cell" : primary.UsesNearJump ? " mode=near5" : " mode=abs14");
            sb.Append(" tramp=0x").Append(OriginalEntrypoint.ToInt64().ToString("X"));
            sb.Append(" applied=").Append(IsAppliedNoLock());
            sb.Append(" versions=").Append(codePatches.Count);
            return sb.ToString();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;

            DetourWatchdog.Unregister(this);
            cellPatch?.Dispose();

            foreach (var patch in codePatches)
            {
                lock (GlobalSync)
                    GlobalPatchedCode.Remove(patch.Target);

                patch.Dispose();
            }

            codePatches.Clear();
            replacementRoot = null;
        }
    }

    private bool IsAppliedNoLock()
    {
        if (disposed)
            return false;

        if (cellPatch is not null && !cellPatch.IsApplied)
            return false;

        for (int i = 0; i < codePatches.Count; i++)
        {
            if (!codePatches[i].IsApplied)
                return false;
        }

        return true;
    }

    private void TrackCodeVersion(IntPtr code, IntPtr activeHandler)
    {
        if (code == IntPtr.Zero || code == activeHandler || patchedCode.Contains(code))
            return;

        lock (GlobalSync)
        {
            if (!GlobalPatchedCode.Add(code))
                return;
        }

        if (!X64NativeDetour.TryCreate(code, activeHandler, out var patch, out _))
        {
            lock (GlobalSync)
                GlobalPatchedCode.Remove(code);
            return;
        }

        codePatches.Add(patch!);
        patchedCode.Add(code);
        ReapplyCount++;
    }

    private static void Prepare(MethodBase method)
    {
        try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
        catch { }
    }

    private static string Describe(MethodBase method) =>
        $"{method.DeclaringType?.Name ?? "?"}.{method.Name}";
}
