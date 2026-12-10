using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Oxide;
using Oxide.Detours;
using Oxide.Diagnostics;
using Oxide.Pipeline;
using Xunit;

namespace Oxide.Tests;

public struct Big24 : IEquatable<Big24>
{
    public long A;
    public long B;
    public long C;

    public Big24(long a, long b, long c) { A = a; B = b; C = c; }
    public bool Equals(Big24 other) => A == other.A && B == other.B && C == other.C;
    public override bool Equals(object? obj) => obj is Big24 o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(A, B, C);
}

public class SampleService
{
    public int Value = 42;

    // Tiny method (compiles to ~4-6 bytes in Tier-1!) to prove 5-byte near-jump works
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int TinyGet() => Value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Add(int a, int b) => a + b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int StaticMul(int a, int b) => a * b;

    // Large struct (>8 bytes) returned from an INSTANCE method -> exercises hidden retbuf ABI (rcx=this, rdx=&retBuf)!
    [MethodImpl(MethodImplOptions.NoInlining)]
    public Big24 MakeBigInstance(long x, long y) => new Big24(Value + x, y * 2, x + y);

    // Large struct returned from a STATIC method -> (rcx=&retBuf, rdx=x, r8=y)
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Big24 MakeBigStatic(long x, long y) => new Big24(x + 1, y + 2, x * y);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public double ManyArgs(int a, double b, long c, int d, double e, int f) => a + b + c + d + e + f;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void RefOutMethod(ref int x, out int doubled)
    {
        x += 10;
        doubled = x * 2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ThrowIfNegative(int x)
    {
        if (x < 0) throw new InvalidOperationException("negative");
        return x * 10;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual int VirtualCompute(int x) => x + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int HotTieredMethod(int x) => (x * 3) + 7;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int ConcurrentTarget(int x) => x + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int GenTarget(int x) => x + 100;
}

public sealed class DerivedService : SampleService
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public override int VirtualCompute(int x) => x * 10;
}

public struct PointStruct
{
    public int X;
    public int Y;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int SumAndBump(int delta)
    {
        X += delta;
        return X + Y;
    }
}

[OxidePatch(typeof(SampleService), nameof(SampleService.GenTarget))]
public static partial class GeneratedSamplePatches
{
    [OxidePrefix]
    public static void Pre(ref int x) => x *= 2;

    [OxidePostfix]
    public static void Post(ref int __result) => __result += 5;
}

public class OxideCoreTests
{
    private static MethodInfo M(Type t, string name) =>
        t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)!;

    [Fact]
    public void ShortTier1Method_Uses5ByteNearJump_AndRestoresCleanly()
    {
        var svc = new SampleService { Value = 77 };
        // Warm it up so Tier-1 compiles a tiny ~4-byte body (`mov eax,[rcx+8]; ret`)!
        for (int i = 0; i < 500; i++)
            _ = svc.TinyGet();
        Thread.Sleep(40);
        for (int i = 0; i < 500; i++)
            _ = svc.TinyGet();

        var m = M(typeof(SampleService), nameof(SampleService.TinyGet));
        using (var patcher = new OxidePatcher("test.short"))
        {
            patcher.Postfix(m, (ref int __result) => __result += 1000);
            Assert.Equal(1077, svc.TinyGet());
        }

        // Cleanly restored
        Assert.Equal(77, svc.TinyGet());
    }

    [Fact]
    public void ComposableChain_Priority_PrefixSkip_Postfix_AndAtomicUnhook()
    {
        var svc = new SampleService();
        var m = M(typeof(SampleService), nameof(SampleService.Add));
        var order = new List<string>();

        using var patcher = new OxidePatcher("test.chain");

        // Low priority prefix runs second
        var hLow = patcher.Prefix(m, (ref int a) => { order.Add("pre-low"); a += 1; }, HookPriority.Low);
        // High priority prefix runs first
        var hHigh = patcher.Prefix(m, (ref int a) => { order.Add("pre-high"); a *= 10; }, HookPriority.High);
        // Postfix doubles the result
        var hPost = patcher.Postfix(m, (ref int __result) => { order.Add("post"); __result *= 2; });

        // a=2 -> pre-high (20) -> pre-low (21) -> orig(21, 3)=24 -> post (48)
        int res = svc.Add(2, 3);
        Assert.Equal(48, res);
        Assert.Equal(new[] { "pre-high", "pre-low", "post" }, order);

        // Atomically dispose ONLY hHigh (zero thread suspension relay swap!)
        order.Clear();
        hHigh.Dispose();
        // a=2 -> pre-low (3) -> orig(3, 3)=6 -> post (12)
        Assert.Equal(12, svc.Add(2, 3));
        Assert.Equal(new[] { "pre-low", "post" }, order);

        // Add a skipping prefix that overrides __result and skips original
        using var hSkip = patcher.Prefix(m, (ref int __result) => { __result = 999; return false; }, HookPriority.First);
        // Skipping prefix sets __result=999, skips orig, postfix still runs -> 1998
        Assert.Equal(1998, svc.Add(2, 3));

        hSkip.Dispose();
        hLow.Dispose();
        hPost.Dispose();
        Assert.Equal(5, svc.Add(2, 3));
    }

    [Fact]
    public void NestedTypedDetours_ChainOriginalsCorrectly()
    {
        var m = M(typeof(SampleService), nameof(SampleService.StaticMul));
        using var patcher = new OxidePatcher("test.detours");

        patcher.Detour(m, (Func<int, int, int> orig, int a, int b) => orig(a + 1, b) + 100, HookPriority.High);
        patcher.Detour(m, (Func<int, int, int> orig, int a, int b) => orig(a, b + 2) + 10, HookPriority.Low);

        // High: a=2->3 calls Low(3, 5) + 100; Low: b=5->7 calls orig(3, 7)=21 + 10 = 31; total = 131
        Assert.Equal(131, SampleService.StaticMul(2, 5));
    }

    [Fact]
    public void Finalizer_CanCatchAndSuppressException()
    {
        var svc = new SampleService();
        var m = M(typeof(SampleService), nameof(SampleService.ThrowIfNegative));

        using var patcher = new OxidePatcher("test.fin");
        patcher.Finalizer(m, (Exception? __exception, ref int __result) =>
        {
            if (__exception is not null)
            {
                __result = -777;
                return (Exception?)null; // Swallow exception!
            }
            return null;
        });

        Assert.Equal(50, svc.ThrowIfNegative(5));
        Assert.Equal(-777, svc.ThrowIfNegative(-3));
    }

    [Fact]
    public void HiddenReturnBuffer_LargeStructs_InstanceAndStatic()
    {
        var svc = new SampleService { Value = 10 };
        var mInst = M(typeof(SampleService), nameof(SampleService.MakeBigInstance));
        var mStat = M(typeof(SampleService), nameof(SampleService.MakeBigStatic));

        using var patcher = new OxidePatcher("test.bigstruct");
        patcher.Postfix(mInst, (ref Big24 __result) => __result = new Big24(__result.A + 100, __result.B + 200, __result.C + 300));
        patcher.Postfix(mStat, (ref Big24 __result) => __result = new Big24(__result.A * 2, __result.B * 2, __result.C * 2));

        // Orig instance: (10+5=15, 7*2=14, 5+7=12) -> Postfix: (115, 214, 312)
        Assert.Equal(new Big24(115, 214, 312), svc.MakeBigInstance(5, 7));

        // Orig static: (3+1=4, 4+2=6, 3*4=12) -> Postfix: (8, 12, 24)
        Assert.Equal(new Big24(8, 12, 24), SampleService.MakeBigStatic(3, 4));
    }

    [Fact]
    public void ManyArgs_RefOut_Virtual_AndStructInstanceMethods()
    {
        var svc = new SampleService();
        using var patcher = new OxidePatcher("test.abi");

        // 6+ args including doubles on stack
        var mMany = M(typeof(SampleService), nameof(SampleService.ManyArgs));
        patcher.Postfix(mMany, (ref double __result) => __result += 0.5);
        Assert.Equal(21.5, svc.ManyArgs(1, 2.0, 3, 4, 5.0, 6), 5);

        // ref / out parameters
        var mRefOut = M(typeof(SampleService), nameof(SampleService.RefOutMethod));
        patcher.Postfix(mRefOut, (ref int x, ref int doubled) => { doubled += 1; });
        int val = 5;
        svc.RefOutMethod(ref val, out int dbl);
        Assert.Equal(15, val);
        Assert.Equal(31, dbl);

        // Virtual / override
        SampleService derived = new DerivedService();
        var mVirt = M(typeof(DerivedService), nameof(DerivedService.VirtualCompute));
        patcher.Postfix(mVirt, (ref int __result) => __result += 3);
        Assert.Equal(53, derived.VirtualCompute(5));

        // Value-type struct instance method (ref PointStruct receiver!)
        var mStruct = M(typeof(PointStruct), nameof(PointStruct.SumAndBump));
        patcher.Postfix(mStruct, (ref int __result) => __result *= 10);
        var pt = new PointStruct { X = 2, Y = 3 };
        int s = pt.SumAndBump(4); // X becomes 6, sum=9, postfix->90
        Assert.Equal(6, pt.X);
        Assert.Equal(90, s);
    }

    [Fact]
    public void TieredJitPromotion_HookSurvives50000HotCalls()
    {
        var svc = new SampleService();
        var m = M(typeof(SampleService), nameof(SampleService.HotTieredMethod));

        using var patcher = new OxidePatcher("test.tiered");
        patcher.Postfix(m, (ref int __result) => __result += 1);

        // Hammer hard across multiple sleeps so CoreCLR triggers Tier-0 -> CallCounting -> Tier-1 PGO
        for (int round = 0; round < 5; round++)
        {
            for (int i = 0; i < 10_000; i++)
            {
                int expected = (i * 3) + 7 + 1;
                Assert.Equal(expected, svc.HotTieredMethod(i));
            }
            DetourWatchdog.SweepNow();
            Thread.Sleep(25);
        }
    }

    [Fact]
    public async Task MultiThreadHammer_ConcurrentChainSwapsAndUnhook_NoCrash()
    {
        var svc = new SampleService();
        var m = M(typeof(SampleService), nameof(SampleService.ConcurrentTarget));

        using var cts = new CancellationTokenSource();
        long calls = 0;

        var workers = new Task[6];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    int v = svc.ConcurrentTarget(10);
                    // Valid states: 11 (unhooked), 111 (+100), 1111 (+100+1000), 1011 (+1000)
                    if (v != 11 && v != 111 && v != 1111 && v != 1011)
                        throw new Exception($"Observed torn result: {v}");
                    Interlocked.Increment(ref calls);
                }
            });
        }

        using (var patcher = new OxidePatcher("test.mt"))
        {
            for (int iter = 0; iter < 15; iter++)
            {
                var h1 = patcher.Postfix(m, (ref int __result) => __result += 100);
                await Task.Delay(3);
                var h2 = patcher.Postfix(m, (ref int __result) => __result += 1000);
                await Task.Delay(3);
                h1.Dispose();
                await Task.Delay(3);
                h2.Dispose();
                await Task.Delay(3);
            }
        }

        cts.Cancel();
        await Task.WhenAll(workers);
        Assert.True(calls > 1000);
        Assert.Equal(11, svc.ConcurrentTarget(10));
    }

    private static IntPtr originalGetCurrentProcessId;

    [UnmanagedCallersOnly]
    private static unsafe uint HookedGetCurrentProcessId()
    {
        var orig = (delegate* unmanaged<uint>)originalGetCurrentProcessId;
        return orig() ^ 0x1234u;
    }

    [Fact]
    public unsafe void NativeWin32ExportDetour_HooksAndRestoresKernel32()
    {
        uint realPid = (uint)Environment.ProcessId;
        delegate* unmanaged<uint> hookPtr = &HookedGetCurrentProcessId;

        using (var native = NativeFunctionDetour.CreateFromExport("kernel32.dll", "GetCurrentProcessId", (IntPtr)hookPtr))
        {
            originalGetCurrentProcessId = native.OriginalEntrypoint;
            Assert.True(native.IsApplied);
            Assert.Equal(realPid ^ 0x1234u, GetCurrentProcessIdDirect());
        }

        Assert.Equal(realPid, GetCurrentProcessIdDirect());
    }

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentProcessId")]
    private static extern uint GetCurrentProcessIdDirect();

    [Fact]
    public void RoslynSourceGenerator_EmitsZeroReflectionApply()
    {
        var svc = new SampleService();
        using var patcher = GeneratedSamplePatches.Apply("test.sourcegen");
        // GenTarget(5): Pre doubles x -> 10, orig(10)=110, Post +5 -> 115
        Assert.Equal(115, svc.GenTarget(5));
    }
}
