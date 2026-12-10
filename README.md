# Oxide

Fast, zero-allocation x64 method hooking library for .NET 10.

Supports managed prefixes, postfixes, finalizers, nested detours, native DLL export hooks, and a Roslyn source generator for compile-time validation. Uses W^X ±2GB executable slabs with 5-byte `E9` near-jump relays and atomic handler swaps.

## Benchmark (.NET 10.0.16, x64)

| Scenario | ns / call | Calls / sec | Alloc / call |
|---|---:|---:|---:|
| Direct call | 1.34 | 747,317,131 | 0 B |
| Oxide raw detour (`calli`) | 4.93 | 202,792,041 | 0 B |
| Oxide prefix + postfix | 13.36 | 74,854,333 | 0 B |
| Lib.Harmony 2.3.6 | *unsupported (`PlatformNotSupportedException`)* | — | — |

## Usage

```csharp
using Oxide.Pipeline;

using var oxide = new OxidePatcher("example");
var target = typeof(Calculator).GetMethod(nameof(Calculator.Add))!;

oxide.Prefix(target, (ref int a) => a *= 2, HookPriority.High);
oxide.Postfix(target, (ref int __result) => __result += 1);
oxide.Finalizer(target, (Exception? __exception) => null);
```

With source-generated compile-time checks:

```csharp
[OxidePatch(typeof(Calculator), nameof(Calculator.Add))]
public static partial class CalculatorPatches
{
    [OxidePrefix]
    public static void Pre(ref int a) => a *= 2;

    [OxidePostfix]
    public static void Post(ref int __result) => __result += 1;
}

using var patcher = CalculatorPatches.Apply("example");
```

Native DLL exports:

```csharp
using Oxide.Detours;

using var hook = NativeFunctionDetour.CreateFromExport("kernel32.dll", "GetCurrentProcessId", hookPtr);
```

## Build & Test

```powershell
dotnet test Oxide.Tests/Oxide.Tests.csproj -c Release
dotnet run --project Oxide.Benchmarks/Oxide.Benchmarks.csproj -c Release
```
