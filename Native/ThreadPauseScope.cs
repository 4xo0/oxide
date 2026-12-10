using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Oxide.Diagnostics;

namespace Oxide.Native;

internal sealed unsafe class ThreadPauseScope : IDisposable
{
    private const long NoGcBudget = 1 << 20;
    private static readonly object SuspendGate = new();
    private static int prewarmed;

    private IntPtr[] handles = Array.Empty<IntPtr>();
    private bool[] suspended = Array.Empty<bool>();
    private byte* context;
    private bool noGcRegion;
    private bool gateHeld;
    private bool disposed;

    public bool Safe { get; private set; } = true;

    public ThreadPauseScope() : this(IntPtr.Zero, 0, null, null) { }

    public ThreadPauseScope(IntPtr regionStart, int regionLength, IntPtr[]? originalIps, IntPtr[]? relocatedIps)
    {
        Prewarm();
        Monitor.Enter(SuspendGate);
        gateHeld = true;

        try
        {
            Suspend(regionStart, regionLength, originalIps, relocatedIps);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Suspend(IntPtr regionStart, int regionLength, IntPtr[]? originalIps, IntPtr[]? relocatedIps)
    {
        handles = OpenOtherThreads();
        suspended = new bool[handles.Length];
        context = (byte*)NativeMemory.AlignedAlloc(NativeMethods.ContextSize, NativeMethods.ContextAlignment);
        NativeMemory.Clear(context, NativeMethods.ContextSize);

        if (handles.Length > 0)
        {
            *(uint*)(context + NativeMethods.ContextFlagsOffset) = NativeMethods.ContextControl;
            NativeMethods.GetThreadContext(handles[0], context);
        }

        noGcRegion = TryStartNoGcRegion();

        // No managed allocations from here until Dispose.
        for (int i = 0; i < handles.Length; i++)
        {
            if (NativeMethods.SuspendThread(handles[i]) != uint.MaxValue)
                suspended[i] = true;
        }

        if (regionLength <= 0)
            return;

        long start = regionStart.ToInt64();
        long end = start + regionLength;

        for (int i = 0; i < handles.Length; i++)
        {
            if (!suspended[i])
                continue;

            *(uint*)(context + NativeMethods.ContextFlagsOffset) = NativeMethods.ContextControl;
            if (!NativeMethods.GetThreadContext(handles[i], context))
                continue;

            long rip = *(long*)(context + NativeMethods.ContextRipOffset);
            if (rip <= start || rip >= end)
                continue;

            long moved = 0;
            if (originalIps is not null && relocatedIps is not null)
            {
                for (int k = 0; k < originalIps.Length && k < relocatedIps.Length; k++)
                {
                    if (originalIps[k].ToInt64() == rip)
                    {
                        moved = relocatedIps[k].ToInt64();
                        break;
                    }
                }
            }

            if (moved == 0)
            {
                Safe = false;
                continue;
            }

            *(long*)(context + NativeMethods.ContextRipOffset) = moved;
            *(uint*)(context + NativeMethods.ContextFlagsOffset) = NativeMethods.ContextControl;
            if (!NativeMethods.SetThreadContext(handles[i], context))
                Safe = false;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        for (int i = handles.Length - 1; i >= 0; i--)
        {
            if (suspended[i])
                NativeMethods.ResumeThread(handles[i]);
        }

        if (noGcRegion)
        {
            try
            {
                if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                    GC.EndNoGCRegion();
            }
            catch { }
        }

        for (int i = 0; i < handles.Length; i++)
            NativeMethods.CloseHandle(handles[i]);

        if (context != null)
        {
            NativeMemory.AlignedFree(context);
            context = null;
        }

        if (gateHeld)
        {
            gateHeld = false;
            Monitor.Exit(SuspendGate);
        }
    }

    private static bool TryStartNoGcRegion()
    {
        try { return GC.TryStartNoGCRegion(NoGcBudget, true); }
        catch { return false; }
    }

    private static IntPtr[] OpenOtherThreads()
    {
        uint currentProcess = NativeMethods.GetCurrentProcessId();
        uint currentThread = NativeMethods.GetCurrentThreadId();

        IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.Th32csSnapThread, 0);
        if (snapshot == NativeMethods.InvalidHandleValue)
        {
            OxideLog.Write(NativeMethods.LastWin32Message("CreateToolhelp32Snapshot failed"));
            return Array.Empty<IntPtr>();
        }

        var opened = new List<IntPtr>(64);
        try
        {
            var entry = new NativeMethods.ThreadEntry32 { dwSize = (uint)Marshal.SizeOf<NativeMethods.ThreadEntry32>() };
            if (!NativeMethods.Thread32First(snapshot, ref entry))
                return Array.Empty<IntPtr>();

            do
            {
                if (entry.th32OwnerProcessID != currentProcess || entry.th32ThreadID == currentThread)
                    continue;

                IntPtr thread = NativeMethods.OpenThread(
                    NativeMethods.ThreadSuspendResume | NativeMethods.ThreadQueryInformation |
                    NativeMethods.ThreadGetContext | NativeMethods.ThreadSetContext,
                    false,
                    entry.th32ThreadID);

                if (thread != IntPtr.Zero)
                    opened.Add(thread);
            }
            while (NativeMethods.Thread32Next(snapshot, ref entry));
        }
        finally
        {
            NativeMethods.CloseHandle(snapshot);
        }

        return opened.ToArray();
    }

    private static void Prewarm()
    {
        if (Interlocked.Exchange(ref prewarmed, 1) != 0)
            return;

        string[] names =
        {
            nameof(NativeMethods.CreateToolhelp32Snapshot), nameof(NativeMethods.Thread32First),
            nameof(NativeMethods.Thread32Next), nameof(NativeMethods.OpenThread),
            nameof(NativeMethods.SuspendThread), nameof(NativeMethods.ResumeThread),
            nameof(NativeMethods.GetThreadContext), nameof(NativeMethods.SetThreadContext),
            nameof(NativeMethods.CloseHandle), nameof(NativeMethods.VirtualProtect),
            nameof(NativeMethods.VirtualQuery), nameof(NativeMethods.FlushInstructionCache),
            nameof(NativeMethods.GetCurrentProcess), nameof(NativeMethods.GetCurrentProcessId),
            nameof(NativeMethods.GetCurrentThreadId),
        };

        foreach (string name in names)
        {
            try
            {
                var method = typeof(NativeMethods).GetMethod(name);
                if (method is not null)
                {
                    Marshal.Prelink(method);
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                }
            }
            catch { }
        }

        try { Marshal.GetLastPInvokeError(); }
        catch { }
    }
}
