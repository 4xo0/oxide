using System;
using System.Collections.Generic;
using System.Threading;
using Oxide.Diagnostics;

namespace Oxide.Native;

internal static unsafe class ExecutableSlabAllocator
{
    private const int SlabSize = 64 * 1024;
    private const int DataPageSize = 4 * 1024;
    private const int CodeAreaOffset = DataPageSize;
    private const int CodeAreaSize = SlabSize - DataPageSize;
    private const int MaxCellsPerSlab = DataPageSize / 8;
    private const long MaxNearDistance = 0x7FF0_0000;

    private static readonly object Sync = new();
    private static readonly List<Slab> Slabs = new();

    internal sealed class Slab
    {
        public readonly IntPtr BaseAddress;
        public readonly IntPtr DataPage;
        public readonly IntPtr CodeBase;
        public int NextCellIndex;
        public int NextCodeOffset;

        public Slab(IntPtr baseAddress)
        {
            BaseAddress = baseAddress;
            DataPage = baseAddress;
            CodeBase = baseAddress + CodeAreaOffset;
        }

        public bool IsNear(IntPtr target)
        {
            long t = target.ToInt64();
            long codeStart = CodeBase.ToInt64();
            long codeEnd = BaseAddress.ToInt64() + SlabSize;
            return Math.Abs(codeStart - t) <= MaxNearDistance &&
                   Math.Abs(codeEnd - t) <= MaxNearDistance;
        }

        public bool HasSpace(int codeBytes, bool needCell)
        {
            int aligned = (NextCodeOffset + 15) & ~15;
            return aligned + codeBytes <= CodeAreaSize && (!needCell || NextCellIndex < MaxCellsPerSlab);
        }
    }

    internal readonly struct RelayAndTrampoline
    {
        public readonly IntPtr RelayCode;
        public readonly IntPtr HandlerCell;
        public readonly IntPtr Trampoline;
        public readonly int TrampolineCapacity;
        public readonly bool IsNearTarget;

        public RelayAndTrampoline(IntPtr relayCode, IntPtr handlerCell, IntPtr trampoline, int trampolineCapacity, bool isNearTarget)
        {
            RelayCode = relayCode;
            HandlerCell = handlerCell;
            Trampoline = trampoline;
            TrampolineCapacity = trampolineCapacity;
            IsNearTarget = isNearTarget;
        }
    }

    public static bool TryAllocateAndEmit(
        IntPtr target,
        IntPtr initialHandler,
        int trampolineCapacity,
        Func<IntPtr, int, bool> emitTrampoline,
        out RelayAndTrampoline allocation,
        out string? error)
    {
        allocation = default;
        error = null;

        int alignedTrampCap = (trampolineCapacity + 15) & ~15;
        int totalCodeNeeded = 16 + alignedTrampCap;

        lock (Sync)
        {
            Slab? slab = FindOrCreateSlab(target, totalCodeNeeded, needCell: true, out bool isNear);
            if (slab is null)
            {
                error = "VirtualAlloc failed";
                return false;
            }

            int codeOffset = (slab.NextCodeOffset + 15) & ~15;
            IntPtr relayAddr = slab.CodeBase + codeOffset;
            IntPtr trampAddr = relayAddr + 16;
            IntPtr cellAddr = slab.DataPage + (slab.NextCellIndex * IntPtr.Size);

            Volatile.Write(ref *(IntPtr*)cellAddr, initialHandler);

            if (!NativeMethods.VirtualProtect(relayAddr, (UIntPtr)totalCodeNeeded, NativeMethods.PageReadWrite, out _))
            {
                error = NativeMethods.LastWin32Message("VirtualProtect RW failed");
                return false;
            }

            bool ok;
            try
            {
                long disp = cellAddr.ToInt64() - (relayAddr.ToInt64() + 6);
                if (disp < int.MinValue || disp > int.MaxValue)
                {
                    error = "relay displacement overflow";
                    return false;
                }

                // jmp qword ptr [rip + disp]
                byte* r = (byte*)relayAddr;
                r[0] = 0xFF;
                r[1] = 0x25;
                *(int*)(r + 2) = (int)disp;
                for (int i = 6; i < 16; i++)
                    r[i] = 0xCC;

                ok = emitTrampoline(trampAddr, alignedTrampCap);
            }
            finally
            {
                NativeMethods.FlushInstructionCache(NativeMethods.GetCurrentProcess(), relayAddr, (UIntPtr)totalCodeNeeded);
                NativeMethods.VirtualProtect(relayAddr, (UIntPtr)totalCodeNeeded, NativeMethods.PageExecuteRead, out _);
            }

            if (!ok)
                return false;

            slab.NextCellIndex++;
            slab.NextCodeOffset = codeOffset + totalCodeNeeded;
            allocation = new RelayAndTrampoline(relayAddr, cellAddr, trampAddr, alignedTrampCap, isNear);
            return true;
        }
    }

    public static IntPtr AllocateCodeStub(ReadOnlySpan<byte> code)
    {
        int needed = (code.Length + 15) & ~15;
        lock (Sync)
        {
            Slab? slab = FindOrCreateSlab(IntPtr.Zero, needed, needCell: false, out _);
            if (slab is null)
                NativeMethods.ThrowLastWin32("VirtualAlloc failed");

            int offset = (slab!.NextCodeOffset + 15) & ~15;
            IntPtr addr = slab.CodeBase + offset;

            if (!NativeMethods.VirtualProtect(addr, (UIntPtr)needed, NativeMethods.PageReadWrite, out _))
                NativeMethods.ThrowLastWin32("VirtualProtect RW failed");

            try
            {
                byte* dst = (byte*)addr;
                for (int i = 0; i < code.Length; i++)
                    dst[i] = code[i];
                for (int i = code.Length; i < needed; i++)
                    dst[i] = 0xCC;
            }
            finally
            {
                NativeMethods.FlushInstructionCache(NativeMethods.GetCurrentProcess(), addr, (UIntPtr)needed);
                NativeMethods.VirtualProtect(addr, (UIntPtr)needed, NativeMethods.PageExecuteRead, out _);
            }

            slab.NextCodeOffset = offset + needed;
            return addr;
        }
    }

    private static Slab? FindOrCreateSlab(IntPtr target, int codeBytes, bool needCell, out bool isNear)
    {
        for (int i = 0; i < Slabs.Count; i++)
        {
            var s = Slabs[i];
            if ((target == IntPtr.Zero || s.IsNear(target)) && s.HasSpace(codeBytes, needCell))
            {
                isNear = target != IntPtr.Zero;
                return s;
            }
        }

        isNear = false;
        IntPtr baseAddr = target != IntPtr.Zero ? ReserveNear(target, out isNear) : ReserveAnywhere();
        if (baseAddr == IntPtr.Zero)
            return null;

        // Page 0: RW pointer cells, Pages 1..15: RX code
        if (!NativeMethods.VirtualProtect(baseAddr, (UIntPtr)DataPageSize, NativeMethods.PageReadWrite, out _) ||
            !NativeMethods.VirtualProtect(baseAddr + CodeAreaOffset, (UIntPtr)CodeAreaSize, NativeMethods.PageExecuteRead, out _))
        {
            OxideLog.Write("failed to set W^X slab protections");
            NativeMethods.VirtualFree(baseAddr, UIntPtr.Zero, NativeMethods.MemRelease);
            return null;
        }

        var created = new Slab(baseAddr);
        Slabs.Add(created);
        return created;
    }

    private static IntPtr ReserveAnywhere() =>
        NativeMethods.VirtualAlloc(IntPtr.Zero, (UIntPtr)SlabSize, NativeMethods.MemCommit | NativeMethods.MemReserve, NativeMethods.PageReadWrite);

    private static IntPtr ReserveNear(IntPtr target, out bool isNear)
    {
        long targetAddress = target.ToInt64();
        long granularity = NativeMethods.AllocationGranularity;

        long highLimit = targetAddress + MaxNearDistance;
        for (long cursor = targetAddress; cursor < highLimit;)
        {
            if (!MemoryInfo.TryQuery((IntPtr)cursor, out var info))
                break;

            long regionBase = info.BaseAddress.ToInt64();
            long regionEnd = regionBase + (long)info.RegionSize;

            if (info.State == NativeMethods.MemFree)
            {
                long candidate = (Math.Max(regionBase, cursor) + granularity - 1) & ~(granularity - 1);
                if (candidate + SlabSize <= regionEnd && candidate < highLimit)
                {
                    IntPtr allocated = NativeMethods.VirtualAlloc((IntPtr)candidate, (UIntPtr)SlabSize,
                        NativeMethods.MemCommit | NativeMethods.MemReserve, NativeMethods.PageReadWrite);
                    if (allocated != IntPtr.Zero)
                    {
                        isNear = true;
                        return allocated;
                    }
                }
            }

            cursor = regionEnd <= cursor ? cursor + granularity : regionEnd;
        }

        long lowLimit = Math.Max(granularity, targetAddress - MaxNearDistance);
        for (long cursor = targetAddress & ~(granularity - 1); cursor > lowLimit;)
        {
            if (!MemoryInfo.TryQuery((IntPtr)cursor, out var info))
                break;

            long regionBase = info.BaseAddress.ToInt64();

            if (info.State == NativeMethods.MemFree)
            {
                long regionEnd = regionBase + (long)info.RegionSize;
                long candidate = (Math.Min(regionEnd, cursor + granularity) - SlabSize) & ~(granularity - 1);
                if (candidate >= regionBase && candidate > lowLimit)
                {
                    IntPtr allocated = NativeMethods.VirtualAlloc((IntPtr)candidate, (UIntPtr)SlabSize,
                        NativeMethods.MemCommit | NativeMethods.MemReserve, NativeMethods.PageReadWrite);
                    if (allocated != IntPtr.Zero)
                    {
                        isNear = true;
                        return allocated;
                    }
                }
            }

            cursor = regionBase - granularity;
        }

        isNear = false;
        return ReserveAnywhere();
    }
}
