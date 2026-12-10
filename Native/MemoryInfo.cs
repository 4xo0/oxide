using System;
using System.Runtime.InteropServices;

namespace Oxide.Native;

internal static class MemoryInfo
{
    private static readonly UIntPtr InfoSize = (UIntPtr)Marshal.SizeOf<NativeMethods.MemoryBasicInformation>();

    public static bool TryQuery(IntPtr address, out NativeMethods.MemoryBasicInformation info) =>
        NativeMethods.VirtualQuery(address, out info, InfoSize) != UIntPtr.Zero;

    private static bool IsAccessible(in NativeMethods.MemoryBasicInformation info, uint allowed) =>
        info.State == NativeMethods.MemCommit &&
        (info.Protect & NativeMethods.PageGuard) == 0 &&
        (info.Protect & allowed) != 0;

    public static int GetReadableBytes(IntPtr address, int maxBytes)
    {
        long start = address.ToInt64();
        long cursor = start;
        long limit = start + maxBytes;

        while (cursor < limit)
        {
            if (!TryQuery((IntPtr)cursor, out var info) || !IsAccessible(info, NativeMethods.ReadableProtections))
                break;

            long regionEnd = info.BaseAddress.ToInt64() + (long)info.RegionSize;
            if (regionEnd <= cursor)
                break;

            cursor = regionEnd;
        }

        long available = Math.Min(cursor, limit) - start;
        return available <= 0 ? 0 : (int)available;
    }

    public static bool IsReadable(IntPtr address, int length) =>
        address != IntPtr.Zero && GetReadableBytes(address, length) >= length;

    public static bool IsExecutable(IntPtr address) =>
        address != IntPtr.Zero && TryQuery(address, out var info) && IsAccessible(info, NativeMethods.ExecutableProtections);

    public static bool IsWritable(IntPtr address) =>
        address != IntPtr.Zero && TryQuery(address, out var info) && IsAccessible(info, NativeMethods.WritableProtections);
}
