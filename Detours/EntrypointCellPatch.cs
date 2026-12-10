using System;
using System.Threading;
using Oxide.Diagnostics;
using Oxide.Native;

namespace Oxide.Detours;

internal sealed unsafe class EntrypointCellPatch : IDisposable
{
    private static readonly object PatchLock = new();

    private readonly IntPtr cell;
    private IntPtr replacement;
    private readonly IntPtr original;
    private bool disposed;

    private EntrypointCellPatch(IntPtr cell, IntPtr replacement, IntPtr original)
    {
        this.cell = cell;
        this.replacement = replacement;
        this.original = original;
    }

    public IntPtr Cell => cell;
    public IntPtr CurrentValue => Volatile.Read(ref *(IntPtr*)cell);
    public bool IsApplied => !disposed && CurrentValue == Volatile.Read(ref replacement);
    public int ReapplyCount { get; private set; }

    public static bool TryCreate(IntPtr cell, IntPtr replacement, out EntrypointCellPatch? patch, out string? error)
    {
        patch = null;
        error = null;

        if (cell == IntPtr.Zero || replacement == IntPtr.Zero)
        {
            error = "null cell or replacement";
            return false;
        }

        if (!MemoryInfo.IsReadable(cell, IntPtr.Size))
        {
            error = $"cell 0x{cell.ToInt64():X} is not readable";
            return false;
        }

        var created = new EntrypointCellPatch(cell, replacement, *(IntPtr*)cell);
        if (!created.TryWrite(replacement, out error))
            return false;

        patch = created;
        return true;
    }

    public bool UpdateReplacement(IntPtr newReplacement)
    {
        if (disposed || newReplacement == IntPtr.Zero)
            return false;

        Volatile.Write(ref replacement, newReplacement);
        return TryWrite(newReplacement, out _);
    }

    public bool EnsureApplied()
    {
        if (disposed)
            return false;

        IntPtr expected = Volatile.Read(ref replacement);
        if (CurrentValue == expected)
            return true;

        if (!TryWrite(expected, out string? error))
        {
            OxideLog.Write($"re-apply cell 0x{cell.ToInt64():X} failed: {error}");
            return false;
        }

        ReapplyCount++;
        return true;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        TryWrite(original, out _);
    }

    private bool TryWrite(IntPtr value, out string? error)
    {
        error = null;

        lock (PatchLock)
        {
            bool restoreProtection = false;
            uint oldProtect = 0;

            if (!MemoryInfo.IsWritable(cell))
            {
                uint protection = MemoryInfo.IsExecutable(cell)
                    ? NativeMethods.PageExecuteReadWrite
                    : NativeMethods.PageReadWrite;

                if (!NativeMethods.VirtualProtect(cell, (UIntPtr)IntPtr.Size, protection, out oldProtect))
                {
                    error = NativeMethods.LastWin32Message("VirtualProtect cell failed");
                    return false;
                }

                restoreProtection = true;
            }

            if (((long)cell & (IntPtr.Size - 1)) == 0)
            {
                Volatile.Write(ref *(IntPtr*)cell, value);
            }
            else
            {
                using var pause = new ThreadPauseScope();
                *(IntPtr*)cell = value;
            }

            if (restoreProtection)
                NativeMethods.VirtualProtect(cell, (UIntPtr)IntPtr.Size, oldProtect, out _);

            if (CurrentValue != value)
            {
                error = $"verification failed for cell 0x{cell.ToInt64():X}";
                return false;
            }

            return true;
        }
    }
}
