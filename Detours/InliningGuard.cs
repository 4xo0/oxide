using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Oxide.Diagnostics;

namespace Oxide.Detours;

// Sets CoreCLR MethodDesc::m_wFlags mdfNotInline (0x2000) after verifying layout against probe methods.
internal static unsafe class InliningGuard
{
    private const int FlagsOffset = 6;
    private const ushort FlagStatic = 0x0080;
    private const ushort FlagNotInline = 0x2000;

    private static readonly bool layoutVerified = VerifyLayout();

    public static bool Disable(MethodBase method)
    {
        if (!layoutVerified)
            return false;

        IntPtr desc = method.MethodHandle.Value;
        if (desc == IntPtr.Zero)
            return false;

        ushort* flags = (ushort*)((byte*)desc + FlagsOffset);
        ushort current = *flags;

        if (((current & FlagStatic) != 0) != method.IsStatic)
            return false;

        if ((current & FlagNotInline) != 0)
            return true;

        *flags = (ushort)(current | FlagNotInline);
        return true;
    }

    private static bool VerifyLayout()
    {
        try
        {
            ushort staticNoInline = Read(typeof(InliningGuard).GetMethod(nameof(ProbeStaticNoInline), BindingFlags.NonPublic | BindingFlags.Static)!);
            ushort instanceInlinable = Read(typeof(Probe).GetMethod(nameof(Probe.Instance), BindingFlags.Public | BindingFlags.Instance)!);

            bool ok = (staticNoInline & FlagStatic) != 0
                      && (staticNoInline & FlagNotInline) != 0
                      && (instanceInlinable & FlagStatic) == 0
                      && (instanceInlinable & FlagNotInline) == 0;

            if (!ok)
                OxideLog.Write($"inlining guard disabled (layout 0x{staticNoInline:X4}/0x{instanceInlinable:X4})");

            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static ushort Read(MethodBase method) => *(ushort*)((byte*)method.MethodHandle.Value + FlagsOffset);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ProbeStaticNoInline() => 1;

    private sealed class Probe
    {
        public int Value = 1;
        public int Instance() => Value;
    }
}
