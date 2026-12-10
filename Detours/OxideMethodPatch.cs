using System;
using System.Reflection;
using Oxide.Diagnostics;
using Oxide.Native;

namespace Oxide.Detours;

public sealed unsafe class OxideMethodPatch : IDisposable
{
    private static readonly byte[] ReturnStub = { 0x31, 0xC0, 0xC3 }; // xor eax, eax; ret

    private readonly OxideDetour detour;
    private bool disposed;

    private OxideMethodPatch(MethodBase targetMethod, OxideDetour detour)
    {
        TargetMethod = targetMethod;
        this.detour = detour;
    }

    public MethodBase TargetMethod { get; }
    public bool IsApplied => !disposed && detour.IsApplied;

    public static OxideMethodPatch ReturnVoid(MethodBase targetMethod)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        if (targetMethod is MethodInfo { ReturnType: { } returnType } && returnType != typeof(void))
            OxideLog.Write($"{targetMethod.DeclaringType?.Name}.{targetMethod.Name} returns {returnType.Name}; return-void yields default");

        IntPtr stub = ExecutableSlabAllocator.AllocateCodeStub(ReturnStub);
        return new OxideMethodPatch(targetMethod, OxideDetour.CreateNative(targetMethod, stub));
    }

    public void EnsureApplied()
    {
        if (!disposed)
            detour.EnsureApplied();
    }

    public string Describe() => disposed ? $"{TargetMethod.Name} disposed" : "return-void " + detour.Describe();

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        detour.Dispose();
    }
}
