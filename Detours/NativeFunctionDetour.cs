using System;
using System.Runtime.InteropServices;

namespace Oxide.Detours;

public sealed class NativeFunctionDetour : IDisposable
{
    private readonly X64NativeDetour inner;
    private bool disposed;

    public IntPtr Target => inner.Target;
    public IntPtr OriginalEntrypoint => inner.OriginalEntrypoint;
    public bool IsApplied => !disposed && inner.IsApplied;
    public bool UsesNearJump => inner.UsesNearJump;

    private NativeFunctionDetour(X64NativeDetour inner) => this.inner = inner;

    public static NativeFunctionDetour Create(IntPtr targetFunction, IntPtr replacement) =>
        new(X64NativeDetour.Create(targetFunction, replacement));

    public static NativeFunctionDetour CreateFromExport(string moduleName, string exportName, IntPtr replacement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        ArgumentException.ThrowIfNullOrWhiteSpace(exportName);

        IntPtr module = NativeLibrary.Load(moduleName);
        IntPtr export = NativeLibrary.GetExport(module, exportName);
        return Create(export, replacement);
    }

    public bool SwapHandler(IntPtr newReplacement) => !disposed && inner.UpdateReplacement(newReplacement);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        inner.Dispose();
    }
}
