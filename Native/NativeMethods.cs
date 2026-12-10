using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Oxide.Native;

internal static class NativeMethods
{
    public const uint MemCommit = 0x1000;
    public const uint MemReserve = 0x2000;
    public const uint MemRelease = 0x8000;
    public const uint MemFree = 0x10000;
    public const uint MemImage = 0x1000000;

    public const uint PageNoAccess = 0x01;
    public const uint PageReadOnly = 0x02;
    public const uint PageReadWrite = 0x04;
    public const uint PageWriteCopy = 0x08;
    public const uint PageExecute = 0x10;
    public const uint PageExecuteRead = 0x20;
    public const uint PageExecuteReadWrite = 0x40;
    public const uint PageExecuteWriteCopy = 0x80;
    public const uint PageGuard = 0x100;

    public const uint ReadableProtections =
        PageReadOnly | PageReadWrite | PageWriteCopy | PageExecuteRead | PageExecuteReadWrite | PageExecuteWriteCopy;

    public const uint WritableProtections =
        PageReadWrite | PageWriteCopy | PageExecuteReadWrite | PageExecuteWriteCopy;

    public const uint ExecutableProtections =
        PageExecute | PageExecuteRead | PageExecuteReadWrite | PageExecuteWriteCopy;

    public const long AllocationGranularity = 0x10000;

    public const uint Th32csSnapThread = 0x00000004;
    public const uint ThreadSuspendResume = 0x0002;
    public const uint ThreadGetContext = 0x0008;
    public const uint ThreadSetContext = 0x0010;
    public const uint ThreadQueryInformation = 0x0040;

    // x64 CONTEXT: sizeof == 0x4D0, 16-byte aligned. Only ContextFlags/Rip are touched.
    public const int ContextSize = 0x4D0;
    public const int ContextAlignment = 16;
    public const int ContextFlagsOffset = 0x30;
    public const int ContextRipOffset = 0xF8;
    public const uint ContextControl = 0x00100001;

    public static readonly IntPtr InvalidHandleValue = new(-1);

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32")]
    public static extern uint GetCurrentProcessId();

    [DllImport("kernel32")]
    public static extern uint GetCurrentThreadId();

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool Thread32First(IntPtr hSnapshot, ref ThreadEntry32 lpte);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool Thread32Next(IntPtr hSnapshot, ref ThreadEntry32 lpte);

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr OpenThread(uint dwDesiredAccess, bool bInheritHandle, uint dwThreadId);

    [DllImport("kernel32", SetLastError = true)]
    public static extern uint SuspendThread(IntPtr hThread);

    [DllImport("kernel32", SetLastError = true)]
    public static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32", SetLastError = true)]
    public static extern unsafe bool GetThreadContext(IntPtr hThread, byte* lpContext);

    [DllImport("kernel32", SetLastError = true)]
    public static extern unsafe bool SetThreadContext(IntPtr hThread, byte* lpContext);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32", SetLastError = true)]
    public static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    public static void ThrowLastWin32(string operation)
    {
        throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    public static string LastWin32Message(string operation) =>
        $"{operation} (win32 error {Marshal.GetLastWin32Error()})";

    [StructLayout(LayoutKind.Sequential)]
    public struct ThreadEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }
}
