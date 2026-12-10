using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Iced.Intel;
using Oxide.Diagnostics;
using Oxide.Native;

namespace Oxide.Detours;

internal sealed unsafe class X64NativeDetour : IDisposable
{
    private const int NearJumpSize = 5;
    private const int AbsoluteJumpSize = 14;
    private const int MaxPatchSize = 64;
    private const int TrampolineCapacity = 192;
    private const int MaxInstallAttempts = 64;

    private static readonly object PatchLock = new();

    private readonly IntPtr target;
    private IntPtr replacement;
    private readonly byte[] originalBytes;
    private readonly byte[] patchBytes;
    private readonly int patchSize;
    private readonly int jumpSize;
    private readonly IntPtr trampoline;
    private readonly IntPtr relayCell;
    private readonly IntPtr[] originalIps;
    private readonly IntPtr[] relocatedIps;
    private bool disposed;
    private bool readableConfirmed;

    public IntPtr Target => target;
    public IntPtr Replacement => Volatile.Read(ref replacement);
    public IntPtr OriginalEntrypoint => trampoline;
    public int PatchSize => patchSize;
    public bool UsesNearJump => relayCell != IntPtr.Zero;
    public int ReapplyCount { get; private set; }

    private X64NativeDetour(
        IntPtr target,
        IntPtr replacement,
        IntPtr trampoline,
        IntPtr relayCell,
        byte[] originalBytes,
        byte[] patchBytes,
        int patchSize,
        int jumpSize,
        IntPtr[] originalIps,
        IntPtr[] relocatedIps)
    {
        this.target = target;
        this.replacement = replacement;
        this.trampoline = trampoline;
        this.relayCell = relayCell;
        this.originalBytes = originalBytes;
        this.patchBytes = patchBytes;
        this.patchSize = patchSize;
        this.jumpSize = jumpSize;
        this.originalIps = originalIps;
        this.relocatedIps = relocatedIps;
    }

    public bool IsApplied
    {
        get
        {
            if (disposed)
                return false;

            if (relayCell != IntPtr.Zero && Volatile.Read(ref *(IntPtr*)relayCell) != Volatile.Read(ref replacement))
                return false;

            if (!readableConfirmed)
            {
                if (!MemoryInfo.IsReadable(target, jumpSize))
                    return false;
                readableConfirmed = true;
            }

            byte* p = (byte*)target;
            for (int i = 0; i < jumpSize; i++)
            {
                if (p[i] != patchBytes[i])
                    return false;
            }

            return true;
        }
    }

    public static X64NativeDetour Create(IntPtr target, IntPtr replacement)
    {
        if (!TryCreate(target, replacement, out var detour, out string? error))
            throw new InvalidOperationException(error);

        return detour!;
    }

    public static bool TryCreate(IntPtr target, IntPtr replacement, out X64NativeDetour? detour, out string? error) =>
        TryCreateCore(target, replacement, selfTrampoline: false, out detour, out error);

    public static bool TryCreateSelfTrampoline(IntPtr target, out X64NativeDetour? detour, out string? error) =>
        TryCreateCore(target, IntPtr.Zero, selfTrampoline: true, out detour, out error);

    private static bool TryCreateCore(
        IntPtr target,
        IntPtr replacement,
        bool selfTrampoline,
        out X64NativeDetour? detour,
        out string? error)
    {
        detour = null;
        error = null;

        if (target == IntPtr.Zero)
        {
            error = "target entrypoint is null";
            return false;
        }

        if (!selfTrampoline && replacement == IntPtr.Zero)
        {
            error = "replacement entrypoint is null";
            return false;
        }

        if (!TryDecodePatchPlan(target, NearJumpSize, out Instruction[] chosenInstructions, out int chosenPatchSize, out error))
            return false;

        int chosenJumpSize = NearJumpSize;
        IntPtr[] relocatedIps = Array.Empty<IntPtr>();
        string? emitError = null;

        if (!ExecutableSlabAllocator.TryAllocateAndEmit(
                target,
                replacement,
                TrampolineCapacity,
                (trampAddr, cap) =>
                {
                    if (Math.Abs(trampAddr.ToInt64() - target.ToInt64()) > 0x7FF0_0000)
                    {
                        if (!TryDecodePatchPlan(target, AbsoluteJumpSize, out var absIns, out int absSize, out emitError))
                            return false;
                        chosenInstructions = absIns;
                        chosenPatchSize = absSize;
                        chosenJumpSize = AbsoluteJumpSize;
                    }

                    return TryEmitTrampoline(target, trampAddr, cap, chosenInstructions, chosenPatchSize, out relocatedIps, out emitError);
                },
                out var alloc,
                out string? allocError))
        {
            error = emitError ?? allocError ?? "trampoline allocation failed";
            return false;
        }

        IntPtr effectiveReplacement = selfTrampoline ? alloc.Trampoline : replacement;
        if (selfTrampoline)
            Volatile.Write(ref *(IntPtr*)alloc.HandlerCell, effectiveReplacement);

        var originalBytes = new byte[chosenPatchSize];
        Marshal.Copy(target, originalBytes, 0, chosenPatchSize);

        var originalIps = new IntPtr[chosenInstructions.Length];
        for (int i = 0; i < chosenInstructions.Length; i++)
            originalIps[i] = (IntPtr)(long)chosenInstructions[i].IP;

        var patchBytes = new byte[chosenPatchSize];
        IntPtr relayCell = IntPtr.Zero;

        if (chosenJumpSize == NearJumpSize)
        {
            long rel = alloc.RelayCode.ToInt64() - (target.ToInt64() + NearJumpSize);
            if (rel < int.MinValue || rel > int.MaxValue)
            {
                error = "near jump displacement out of range";
                return false;
            }
            BuildNearJumpBytes(patchBytes, (int)rel);
            relayCell = alloc.HandlerCell;
        }
        else
        {
            BuildAbsoluteJumpBytes(patchBytes, effectiveReplacement);
        }

        var created = new X64NativeDetour(
            target, effectiveReplacement, alloc.Trampoline, relayCell,
            originalBytes, patchBytes, chosenPatchSize, chosenJumpSize, originalIps, relocatedIps);

        if (!created.TryWritePatch(out error))
        {
            created.Dispose();
            return false;
        }

        detour = created;
        return true;
    }

    public bool UpdateReplacement(IntPtr newReplacement)
    {
        if (disposed || newReplacement == IntPtr.Zero)
            return false;

        Volatile.Write(ref replacement, newReplacement);

        if (relayCell != IntPtr.Zero)
        {
            Volatile.Write(ref *(IntPtr*)relayCell, newReplacement);
            return true;
        }

        BuildAbsoluteJumpBytes(patchBytes, newReplacement);
        return TryWritePatch(out _);
    }

    public bool EnsureApplied()
    {
        if (disposed)
            return false;

        if (relayCell != IntPtr.Zero)
        {
            IntPtr expected = Volatile.Read(ref replacement);
            if (Volatile.Read(ref *(IntPtr*)relayCell) != expected)
                Volatile.Write(ref *(IntPtr*)relayCell, expected);
        }

        if (IsApplied)
            return true;

        if (!TryWritePatch(out string? error))
        {
            OxideLog.Write($"re-apply at 0x{target.ToInt64():X} failed: {error}");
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

        if (relayCell != IntPtr.Zero && trampoline != IntPtr.Zero)
            Volatile.Write(ref *(IntPtr*)relayCell, trampoline);

        if (!TryWriteBytes(originalBytes, out string? error))
            OxideLog.Write($"restore at 0x{target.ToInt64():X} failed: {error}");
    }

    private bool TryWritePatch(out string? error)
    {
        if (!TryWriteBytes(patchBytes, out error))
            return false;

        if (!IsApplied)
        {
            error = $"verification failed at 0x{target.ToInt64():X}";
            return false;
        }

        return true;
    }

    private bool TryWriteBytes(byte[] bytes, out string? error)
    {
        error = null;

        lock (PatchLock)
        {
            for (int attempt = 0; attempt < MaxInstallAttempts; attempt++)
            {
                bool blocked;
                bool protectFailed = false;
                int protectError = 0;

                fixed (byte* source = bytes)
                {
                    using var pause = new ThreadPauseScope(target, patchSize, originalIps, relocatedIps);
                    blocked = !pause.Safe;

                    if (!blocked)
                    {
                        if (NativeMethods.VirtualProtect(target, (UIntPtr)patchSize, NativeMethods.PageExecuteReadWrite, out uint oldProtect))
                        {
                            byte* destination = (byte*)target;
                            for (int i = 0; i < patchSize; i++)
                                destination[i] = source[i];

                            NativeMethods.FlushInstructionCache(NativeMethods.GetCurrentProcess(), target, (UIntPtr)patchSize);
                            NativeMethods.VirtualProtect(target, (UIntPtr)patchSize, oldProtect, out _);
                        }
                        else
                        {
                            protectFailed = true;
                            protectError = Marshal.GetLastPInvokeError();
                        }
                    }
                }

                if (protectFailed)
                {
                    error = $"VirtualProtect failed at 0x{target.ToInt64():X} (win32 {protectError})";
                    return false;
                }

                if (!blocked)
                    return true;

                Thread.Sleep(1);
            }

            error = $"thread stayed inside patch region 0x{target.ToInt64():X}";
            return false;
        }
    }

    private static bool TryDecodePatchPlan(IntPtr target, int minimumSize, out Instruction[] instructions, out int patchSize, out string? error)
    {
        instructions = Array.Empty<Instruction>();
        patchSize = 0;
        error = null;

        int readableBytes = MemoryInfo.GetReadableBytes(target, MaxPatchSize);
        if (readableBytes < minimumSize)
        {
            error = $"target 0x{target.ToInt64():X} only has {readableBytes} readable bytes";
            return false;
        }

        var bytes = new byte[readableBytes];
        Marshal.Copy(target, bytes, 0, bytes.Length);

        var reader = new ByteArrayCodeReader(bytes);
        var decoder = Decoder.Create(64, reader);
        decoder.IP = (ulong)target.ToInt64();

        var decoded = new List<Instruction>();
        int size = 0;

        while (size < minimumSize)
        {
            if (reader.Position >= bytes.Length)
            {
                error = "could not decode enough bytes";
                return false;
            }

            var instruction = decoder.Decode();
            if (instruction.IsInvalid)
            {
                error = $"invalid instruction at 0x{instruction.IP:X}";
                return false;
            }

            // Allow overwriting trailing INT3/NOP alignment padding after an early RET.
            if (instruction.Mnemonic == Mnemonic.Ret && size + instruction.Length < minimumSize)
            {
                decoded.Add(instruction);
                int padSize = size + instruction.Length;

                while (padSize < minimumSize)
                {
                    if (reader.Position >= bytes.Length)
                    {
                        error = $"target 0x{target.ToInt64():X} ends after {size + instruction.Length} bytes";
                        return false;
                    }

                    var padIns = decoder.Decode();
                    if (padIns.IsInvalid || padIns.Mnemonic is not (Mnemonic.Int3 or Mnemonic.Nop))
                    {
                        error = $"target 0x{target.ToInt64():X} ends after {size + instruction.Length} bytes";
                        return false;
                    }

                    padSize += padIns.Length;
                }

                size = padSize;
                break;
            }

            if (instruction.Mnemonic == Mnemonic.Int3 && size + instruction.Length < minimumSize)
            {
                error = $"target 0x{target.ToInt64():X} hits INT3 after {size + instruction.Length} bytes";
                return false;
            }

            decoded.Add(instruction);
            size += instruction.Length;
        }

        instructions = decoded.ToArray();
        patchSize = size;
        return true;
    }

    private static bool TryEmitTrampoline(
        IntPtr target,
        IntPtr trampoline,
        int capacity,
        Instruction[] instructions,
        int patchSize,
        out IntPtr[] relocatedIps,
        out string? error)
    {
        relocatedIps = Array.Empty<IntPtr>();
        error = null;

        var writer = new NativeMemoryCodeWriter((byte*)trampoline, capacity);
        var block = new InstructionBlock(writer, instructions, (ulong)trampoline.ToInt64());
        if (!BlockEncoder.TryEncode(64, block, out string? encoderError, out BlockEncoderResult result, BlockEncoderOptions.ReturnNewInstructionOffsets))
        {
            error = $"trampoline relocation failed: {encoderError}";
            return false;
        }

        var offsets = result.NewInstructionOffsets;
        relocatedIps = new IntPtr[instructions.Length];
        for (int i = 0; i < relocatedIps.Length; i++)
        {
            relocatedIps[i] = offsets is not null && i < offsets.Length && offsets[i] != uint.MaxValue
                ? (IntPtr)(trampoline.ToInt64() + offsets[i])
                : IntPtr.Zero;
        }

        int used = writer.Position;
        if (used + AbsoluteJumpSize > capacity)
        {
            error = "trampoline exceeded reserved capacity";
            return false;
        }

        WriteAbsoluteJump((byte*)trampoline + used, target + patchSize);
        return true;
    }

    private static void BuildNearJumpBytes(byte[] buffer, int rel32)
    {
        buffer[0] = 0xE9;
        fixed (byte* p = buffer)
            *(int*)(p + 1) = rel32;

        for (int i = NearJumpSize; i < buffer.Length; i++)
            buffer[i] = 0x90;
    }

    private static void BuildAbsoluteJumpBytes(byte[] buffer, IntPtr destination)
    {
        fixed (byte* p = buffer)
            WriteAbsoluteJump(p, destination);

        for (int i = AbsoluteJumpSize; i < buffer.Length; i++)
            buffer[i] = 0x90;
    }

    private static void WriteAbsoluteJump(byte* p, IntPtr destination)
    {
        p[0] = 0xFF;
        p[1] = 0x25;
        *(int*)(p + 2) = 0;
        *(long*)(p + 6) = destination.ToInt64();
    }
}
