using System;
using Oxide.Native;

namespace Oxide.Detours;

internal enum ClrStubKind
{
    Code = 0,
    FixupPrecode,
    StubPrecode,
    CallCountingStub,
}

internal static unsafe class ClrEntrypoints
{
    public const int StubProbeSize = 24;
    private const int MaxResolveDepth = 8;

    public static ClrStubKind Classify(IntPtr address, out IntPtr targetCell)
    {
        targetCell = IntPtr.Zero;

        if (address == IntPtr.Zero || !MemoryInfo.IsReadable(address, StubProbeSize))
            return ClrStubKind.Code;

        byte* p = (byte*)address;

        // FixupPrecode: jmp [rip+Target] / mov r10,[rip+MethodDesc] / jmp [rip+Thunk]
        if (p[0] == 0xFF && p[1] == 0x25 &&
            p[6] == 0x4C && p[7] == 0x8B && p[8] == 0x15 &&
            p[13] == 0xFF && p[14] == 0x25)
        {
            targetCell = (IntPtr)(p + 6 + *(int*)(p + 2));
            return ClrStubKind.FixupPrecode;
        }

        // StubPrecode: mov r10,[rip+Data] / jmp [rip+Target]
        if (p[0] == 0x4C && p[1] == 0x8B && p[2] == 0x15 &&
            p[7] == 0xFF && p[8] == 0x25)
        {
            targetCell = (IntPtr)(p + 13 + *(int*)(p + 9));
            return ClrStubKind.StubPrecode;
        }

        // CallCountingStub: mov rax,[rip+Cell] / dec word [rax] / je / jmp [rip+Target] / jmp [rip+Thunk]
        if (p[0] == 0x48 && p[1] == 0x8B && p[2] == 0x05 &&
            p[7] == 0x66 && p[8] == 0xFF && p[10] == 0x74 &&
            p[12] == 0xFF && p[13] == 0x25 &&
            p[18] == 0xFF && p[19] == 0x25)
        {
            targetCell = (IntPtr)(p + 18 + *(int*)(p + 14));
            return ClrStubKind.CallCountingStub;
        }

        return ClrStubKind.Code;
    }

    public static bool TryResolveCode(IntPtr entryPoint, IntPtr ignore, out IntPtr code, out string? failure)
    {
        code = IntPtr.Zero;
        failure = null;
        IntPtr current = entryPoint;

        for (int depth = 0; depth < MaxResolveDepth; depth++)
        {
            if (current == IntPtr.Zero)
            {
                failure = "null entrypoint";
                return false;
            }

            if (ignore != IntPtr.Zero && current == ignore)
            {
                failure = "already redirected to handler";
                return false;
            }

            var kind = Classify(current, out IntPtr cell);
            if (kind == ClrStubKind.Code)
            {
                if (!MemoryInfo.IsExecutable(current))
                {
                    failure = $"0x{current.ToInt64():X} is not executable";
                    return false;
                }

                if (IsInsideRuntime(current))
                {
                    failure = $"0x{current.ToInt64():X} is inside coreclr.dll";
                    return false;
                }

                code = current;
                return true;
            }

            if (!MemoryInfo.IsReadable(cell, IntPtr.Size))
            {
                failure = $"{kind} at 0x{current.ToInt64():X} has unreadable cell";
                return false;
            }

            IntPtr next = *(IntPtr*)cell;
            if (next == current)
            {
                failure = $"{kind} at 0x{current.ToInt64():X} points at itself";
                return false;
            }

            if (kind == ClrStubKind.FixupPrecode && next == current + 6)
            {
                failure = $"unresolved FixupPrecode at 0x{current.ToInt64():X}";
                return false;
            }

            current = next;
        }

        failure = "entrypoint chain did not terminate";
        return false;
    }

    private static long runtimeStart = -1;
    private static long runtimeEnd;

    private static bool IsInsideRuntime(IntPtr address)
    {
        if (runtimeStart < 0)
        {
            IntPtr module = NativeMethods.GetModuleHandleW("coreclr.dll");
            if (module == IntPtr.Zero)
            {
                runtimeStart = 0;
                runtimeEnd = 0;
            }
            else
            {
                byte* image = (byte*)module;
                int ntOffset = *(int*)(image + 0x3C);
                uint sizeOfImage = *(uint*)(image + ntOffset + 0x50);
                runtimeEnd = module.ToInt64() + sizeOfImage;
                runtimeStart = module.ToInt64();
            }
        }

        long a = address.ToInt64();
        return a >= runtimeStart && a < runtimeEnd;
    }

    public static bool TryGetIndirectionCell(IntPtr methodPtr, out IntPtr cell)
    {
        var kind = Classify(methodPtr, out cell);
        if (kind is ClrStubKind.FixupPrecode or ClrStubKind.StubPrecode &&
            MemoryInfo.IsReadable(cell, IntPtr.Size))
        {
            return true;
        }

        cell = IntPtr.Zero;
        return false;
    }
}
