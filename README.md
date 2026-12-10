# Oxide

High-performance, zero-overhead, x64 method hooking framework for .NET 10.

Features managed prefix hooks, postfix hooks, finalizer hooks, nested detours, native DLL export hooks, and Roslyn source generator for compile-time verification. Implemented with W^X ±2GB executable slab relayed `E9` near-jumps and atomic handler switches.

## Benchmark (.NET 10.0.16, x64)

| Scenario | ns / call | Calls / sec | Alloc / call |
|---|---:|---:|---:|
| Direct call | 1.34 | 747,317,131 | 0 B |
| Oxide raw detour (`calli`) | 4.93 | 202,792,041 | 0 B |
| Oxide prefix + postfix | 13.36 | 74,854,333 | 0 B |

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
