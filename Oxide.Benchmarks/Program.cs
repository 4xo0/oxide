using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Oxide.Detours;
using Oxide.Pipeline;

namespace Oxide.Benchmarks;

public sealed class BenchTargets
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int Baseline(int a, int b) => (a * 3) ^ b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int OxideRaw(int a, int b) => (a * 3) ^ b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int OxideChain(int a, int b) => (a * 3) ^ b;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public int HarmonyPatch(int a, int b) => (a * 3) ^ b;
}

internal static unsafe class Program
{
    private static IntPtr rawOrigPtr;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RawDetourHandler(BenchTargets self, int a, int b)
    {
        var orig = (delegate* managed<BenchTargets, int, int, int>)rawOrigPtr;
        return orig(self, a + 1, b) + 1;
    }

    private static void OxidePrefix(ref int a) => a += 1;
    private static void OxidePostfix(ref int __result) => __result += 1;

    private static void HarmonyPrefix(ref int a) => a += 1;
    private static void HarmonyPostfix(ref int __result) => __result += 1;

    public static void Main()
    {
        Console.WriteLine($"Oxide vs Lib.Harmony Benchmark (.NET {Environment.Version}, x64)");
        Console.WriteLine(new string('-', 72));
        Console.WriteLine($"{"Scenario",-30} | {"ns / call",10} | {"Calls/sec",14} | {"Alloc/call",10}");
        Console.WriteLine(new string('-', 72));

        var targets = new BenchTargets();

        // 1. Direct Baseline
        Measure("Direct unhooked call", () =>
        {
            int acc = 0;
            for (int i = 0; i < Iterations; i++)
                acc += targets.Baseline(i, 7);
            return acc;
        });

        // 2. Oxide Raw Direct Detour
        var mRaw = typeof(BenchTargets).GetMethod(nameof(BenchTargets.OxideRaw))!;
        using (var rawDetour = OxideDetour.Create(mRaw, (Func<BenchTargets, int, int, int>)RawDetourHandler))
        {
            rawOrigPtr = rawDetour.OriginalEntrypoint;
            Measure("Oxide Raw Detour (calli)", () =>
            {
                int acc = 0;
                for (int i = 0; i < Iterations; i++)
                    acc += targets.OxideRaw(i, 7);
                return acc;
            });
        }

        // 3. Oxide Composable Chain (Prefix + Postfix)
        var mChain = typeof(BenchTargets).GetMethod(nameof(BenchTargets.OxideChain))!;
        using (var patcher = new OxidePatcher("bench.oxide"))
        {
            patcher.Prefix(mChain, typeof(Program).GetMethod(nameof(OxidePrefix), BindingFlags.NonPublic | BindingFlags.Static)!);
            patcher.Postfix(mChain, typeof(Program).GetMethod(nameof(OxidePostfix), BindingFlags.NonPublic | BindingFlags.Static)!);

            Measure("Oxide Prefix + Postfix", () =>
            {
                int acc = 0;
                for (int i = 0; i < Iterations; i++)
                    acc += targets.OxideChain(i, 7);
                return acc;
            });
        }

        // 4. Lib.Harmony (Prefix + Postfix)
        try
        {
            var mHarm = typeof(BenchTargets).GetMethod(nameof(BenchTargets.HarmonyPatch))!;
            var harmony = new Harmony("bench.harmony");
            harmony.Patch(
                mHarm,
                prefix: new HarmonyMethod(typeof(Program).GetMethod(nameof(HarmonyPrefix), BindingFlags.NonPublic | BindingFlags.Static)!),
                postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(HarmonyPostfix), BindingFlags.NonPublic | BindingFlags.Static)!));

            Measure("Lib.Harmony Prefix + Postfix", () =>
            {
                int acc = 0;
                for (int i = 0; i < Iterations; i++)
                    acc += targets.HarmonyPatch(i, 7);
                return acc;
            });

            harmony.UnpatchAll("bench.harmony");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Lib.Harmony failed on .NET {Environment.Version}: {ex.GetType().Name}: {ex.Message}");
        }

        Console.WriteLine(new string('-', 72));
    }

    private const int Iterations = 5_000_000;

    private static void Measure(string name, Func<int> run)
    {
        // Warmup to Tier-1
        _ = run();
        GC.Collect();
        GC.WaitForPendingFinalizers();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        int sink = run();
        sw.Stop();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double nsPerCall = (sw.Elapsed.TotalNanoseconds) / Iterations;
        double cps = Iterations / sw.Elapsed.TotalSeconds;
        long bytesPerCall = Math.Max(0, allocAfter - allocBefore) / Iterations;
        GC.KeepAlive(sink);

        Console.WriteLine($"{name,-30} | {nsPerCall,10:F2} | {cps,14:N0} | {bytesPerCall,8} B");
    }
}
