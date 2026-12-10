using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Oxide.Pipeline;

internal sealed class CompiledDispatcher
{
    public readonly MethodInfo Method;
    public readonly IntPtr Entrypoint;
    public readonly object[] KeepAlive;

    public CompiledDispatcher(MethodInfo method, IntPtr entrypoint, object[] keepAlive)
    {
        Method = method;
        Entrypoint = entrypoint;
        KeepAlive = keepAlive;
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public static class OxideRuntimeSlots
{
    private static readonly object SlotSync = new();
    private static Delegate[] slots = new Delegate[64];
    private static int count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Delegate Get(int index) => slots[index];

    internal static int Register(Delegate del)
    {
        lock (SlotSync)
        {
            int idx = count;
            if (idx >= slots.Length)
            {
                var bigger = new Delegate[slots.Length * 2];
                Array.Copy(slots, bigger, slots.Length);
                slots = bigger;
            }
            slots[idx] = del;
            count = idx + 1;
            return idx;
        }
    }
}

internal static unsafe class DynamicTrampolineEmitter
{
    private static readonly ModuleBuilder DynamicModule = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("Oxide.DynamicDispatchers"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("Dispatchers");
    private static int nextTypeId;

    private static readonly MethodInfo GetSlotMethod =
        typeof(OxideRuntimeSlots).GetMethod(nameof(OxideRuntimeSlots.Get), BindingFlags.Public | BindingFlags.Static)!;

    public static TDelegate CreateOriginalInvoker<TDelegate>(MethodBase target, IntPtr originalEntrypoint)
        where TDelegate : Delegate =>
        (TDelegate)CreateOriginalInvoker(typeof(TDelegate), target, originalEntrypoint);

    public static Delegate CreateOriginalInvoker(Type delegateType, MethodBase target, IntPtr originalEntrypoint)
    {
        MethodInfo invoke = delegateType.GetMethod("Invoke")
            ?? throw new ArgumentException($"{delegateType.Name} is not a delegate type.", nameof(delegateType));

        Type returnType = GetReturnType(target);
        bool hasThis = !target.IsStatic;
        var targetParams = target.GetParameters();
        var delParams = invoke.GetParameters();

        if (invoke.ReturnType != returnType)
            throw new InvalidOperationException($"Return type mismatch: {invoke.ReturnType.Name} != {returnType.Name}");

        int expectedCount = targetParams.Length + (hasThis ? 1 : 0);
        if (delParams.Length != expectedCount)
            throw new InvalidOperationException($"Parameter count mismatch for {target.DeclaringType?.Name}.{target.Name}");

        var dmParamTypes = new Type[delParams.Length];
        for (int i = 0; i < delParams.Length; i++)
            dmParamTypes[i] = delParams[i].ParameterType;

        var dm = new DynamicMethod(
            $"Oxide_Orig_{target.DeclaringType?.Name}_{target.Name}",
            returnType,
            dmParamTypes,
            typeof(DynamicTrampolineEmitter).Module,
            skipVisibility: true);

        var il = dm.GetILGenerator();
        for (int i = 0; i < dmParamTypes.Length; i++)
            EmitLdarg(il, i);

        var calliParamTypes = new Type[targetParams.Length];
        for (int i = 0; i < targetParams.Length; i++)
            calliParamTypes[i] = targetParams[i].ParameterType;

        EmitIntPtr(il, originalEntrypoint);
        il.EmitCalli(
            OpCodes.Calli,
            hasThis ? CallingConventions.Standard | CallingConventions.HasThis : CallingConventions.Standard,
            returnType,
            calliParamTypes,
            null);
        il.Emit(OpCodes.Ret);

        var del = dm.CreateDelegate(delegateType);
        RuntimeHelpers.PrepareDelegate(del);
        return del;
    }

    public static CompiledDispatcher CompileChain(
        MethodBase target,
        IntPtr originalEntrypoint,
        IReadOnlyList<MethodHookEntry> prefixes,
        IReadOnlyList<MethodHookEntry> postfixes,
        IReadOnlyList<MethodHookEntry> finalizers,
        IReadOnlyList<MethodHookEntry> detours)
    {
        bool hasThis = !target.IsStatic;
        Type? declaring = target.DeclaringType;
        Type returnType = GetReturnType(target);
        bool hasReturn = returnType != typeof(void);
        ParameterInfo[] targetParams = target.GetParameters();

        // Windows x64 instance methods returning large structs pass rcx=this, rdx=&retBuf, r8=arg0...
        bool instanceHiddenRetBuf = hasThis && IsHiddenReturnBuffer(returnType);

        var dmParamTypes = new List<Type>();
        int argOffset = 0;
        if (hasThis)
        {
            dmParamTypes.Add(declaring!.IsValueType ? declaring.MakeByRefType() : declaring);
            argOffset++;
        }

        int retBufArgIndex = -1;
        if (instanceHiddenRetBuf)
        {
            retBufArgIndex = dmParamTypes.Count;
            dmParamTypes.Add(typeof(IntPtr));
            argOffset++;
        }

        for (int i = 0; i < targetParams.Length; i++)
            dmParamTypes.Add(targetParams[i].ParameterType);

        Type dmReturnType = instanceHiddenRetBuf ? typeof(IntPtr) : returnType;

        int typeId = Interlocked.Increment(ref nextTypeId);
        TypeBuilder tb = DynamicModule.DefineType(
            $"Oxide_Chain_{typeId}_{declaring?.Name ?? "Global"}_{target.Name}",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        MethodBuilder mb = tb.DefineMethod(
            "Dispatch",
            MethodAttributes.Public | MethodAttributes.Static,
            dmReturnType,
            dmParamTypes.ToArray());

        var il = mb.GetILGenerator();
        var keepAlive = new List<object>();

        LocalBuilder? resultLocal = hasReturn ? il.DeclareLocal(returnType) : null;
        LocalBuilder? runOriginalLocal = prefixes.Count > 0 ? il.DeclareLocal(typeof(bool)) : null;
        LocalBuilder? exceptionLocal = finalizers.Count > 0 ? il.DeclareLocal(typeof(Exception)) : null;

        int topDetourSlot = -1;
        Type? topDetourDelegateType = null;
        if (detours.Count > 0)
        {
            Type origDelType = detours[0].Handler.GetParameters()[0].ParameterType;
            Delegate nextCallable = CreateOriginalInvoker(origDelType, target, originalEntrypoint);
            keepAlive.Add(nextCallable);

            for (int i = detours.Count - 1; i >= 0; i--)
            {
                var detourEntry = detours[i];
                var wrapper = BuildDetourLayerDelegate(origDelType, detourEntry.Handler, detourEntry.DelegateTarget, nextCallable);
                keepAlive.Add(wrapper);
                nextCallable = wrapper;
            }

            topDetourDelegateType = origDelType;
            topDetourSlot = OxideRuntimeSlots.Register(nextCallable);
        }

        if (runOriginalLocal is not null)
        {
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, runOriginalLocal);
        }

        if (exceptionLocal is not null)
            il.BeginExceptionBlock();

        Label afterOriginal = il.DefineLabel();
        for (int i = 0; i < prefixes.Count; i++)
        {
            var prefix = prefixes[i];
            Label skip = il.DefineLabel();
            if (i > 0 && runOriginalLocal is not null)
            {
                il.Emit(OpCodes.Ldloc, runOriginalLocal);
                il.Emit(OpCodes.Brfalse, skip);
            }

            EmitHookInvocation(il, prefix, target, targetParams, hasThis, argOffset, resultLocal, null, keepAlive);

            if (prefix.Handler.ReturnType == typeof(bool) && runOriginalLocal is not null)
                il.Emit(OpCodes.Stloc, runOriginalLocal);
            else if (prefix.Handler.ReturnType != typeof(void))
                il.Emit(OpCodes.Pop);

            il.MarkLabel(skip);
        }

        if (runOriginalLocal is not null)
        {
            il.Emit(OpCodes.Ldloc, runOriginalLocal);
            il.Emit(OpCodes.Brfalse, afterOriginal);
        }

        if (topDetourSlot >= 0 && topDetourDelegateType is not null)
        {
            il.Emit(OpCodes.Ldc_I4, topDetourSlot);
            il.Emit(OpCodes.Call, GetSlotMethod);
            il.Emit(OpCodes.Castclass, topDetourDelegateType);

            if (hasThis)
                EmitLdarg(il, 0);
            for (int i = 0; i < targetParams.Length; i++)
                EmitLdarg(il, argOffset + i);

            il.Emit(OpCodes.Callvirt, topDetourDelegateType.GetMethod("Invoke")!);
        }
        else
        {
            if (hasThis)
                EmitLdarg(il, 0);
            for (int i = 0; i < targetParams.Length; i++)
                EmitLdarg(il, argOffset + i);

            var calliParamTypes = new Type[targetParams.Length];
            for (int i = 0; i < targetParams.Length; i++)
                calliParamTypes[i] = targetParams[i].ParameterType;

            EmitIntPtr(il, originalEntrypoint);
            il.EmitCalli(
                OpCodes.Calli,
                hasThis ? CallingConventions.Standard | CallingConventions.HasThis : CallingConventions.Standard,
                returnType,
                calliParamTypes,
                null);
        }

        if (resultLocal is not null)
            il.Emit(OpCodes.Stloc, resultLocal);

        il.MarkLabel(afterOriginal);

        for (int i = 0; i < postfixes.Count; i++)
        {
            var postfix = postfixes[i];
            EmitHookInvocation(il, postfix, target, targetParams, hasThis, argOffset, resultLocal, null, keepAlive);

            if (resultLocal is not null && postfix.Handler.ReturnType == returnType)
                il.Emit(OpCodes.Stloc, resultLocal);
            else if (postfix.Handler.ReturnType != typeof(void))
                il.Emit(OpCodes.Pop);
        }

        if (exceptionLocal is not null)
        {
            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Stloc, exceptionLocal);
            il.EndExceptionBlock();

            for (int i = 0; i < finalizers.Count; i++)
            {
                var fin = finalizers[i];
                EmitHookInvocation(il, fin, target, targetParams, hasThis, argOffset, resultLocal, exceptionLocal, keepAlive);

                if (fin.Handler.ReturnType == typeof(Exception))
                    il.Emit(OpCodes.Stloc, exceptionLocal);
                else if (fin.Handler.ReturnType != typeof(void))
                    il.Emit(OpCodes.Pop);
            }

            Label noException = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, exceptionLocal);
            il.Emit(OpCodes.Brfalse, noException);
            il.Emit(OpCodes.Ldloc, exceptionLocal);
            il.Emit(OpCodes.Throw);
            il.MarkLabel(noException);
        }

        if (instanceHiddenRetBuf && resultLocal is not null)
        {
            EmitLdarg(il, retBufArgIndex);
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Stobj, returnType);
            EmitLdarg(il, retBufArgIndex);
            il.Emit(OpCodes.Ret);
        }
        else if (resultLocal is not null)
        {
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Ret);
        }
        else
        {
            il.Emit(OpCodes.Ret);
        }

        Type bakedType = tb.CreateType()!;
        MethodInfo bakedMethod = bakedType.GetMethod("Dispatch", BindingFlags.Public | BindingFlags.Static)!;
        RuntimeHelpers.PrepareMethod(bakedMethod.MethodHandle);
        return new CompiledDispatcher(bakedMethod, bakedMethod.MethodHandle.GetFunctionPointer(), keepAlive.ToArray());
    }

    private static Delegate BuildDetourLayerDelegate(
        Type origDelegateType,
        MethodInfo detourMethod,
        object? detourTarget,
        Delegate nextCallable)
    {
        MethodInfo invoke = origDelegateType.GetMethod("Invoke")!;
        ParameterInfo[] origParams = invoke.GetParameters();
        var dmParamTypes = new Type[origParams.Length];
        for (int i = 0; i < origParams.Length; i++)
            dmParamTypes[i] = origParams[i].ParameterType;

        int nextSlot = OxideRuntimeSlots.Register(nextCallable);
        int targetSlot = -1;
        if (detourTarget is not null)
        {
            var directDel = Delegate.CreateDelegate(
                BuildDetourInvokeDelegateType(origDelegateType, origParams, invoke.ReturnType),
                detourTarget,
                detourMethod);
            targetSlot = OxideRuntimeSlots.Register(directDel);
        }

        var dm = new DynamicMethod(
            $"Oxide_Layer_{detourMethod.Name}_{Guid.NewGuid():N}",
            invoke.ReturnType,
            dmParamTypes,
            typeof(DynamicTrampolineEmitter).Module,
            skipVisibility: true);

        var il = dm.GetILGenerator();

        if (targetSlot >= 0)
        {
            Type layerDelType = BuildDetourInvokeDelegateType(origDelegateType, origParams, invoke.ReturnType);
            il.Emit(OpCodes.Ldc_I4, targetSlot);
            il.Emit(OpCodes.Call, GetSlotMethod);
            il.Emit(OpCodes.Castclass, layerDelType);

            il.Emit(OpCodes.Ldc_I4, nextSlot);
            il.Emit(OpCodes.Call, GetSlotMethod);
            il.Emit(OpCodes.Castclass, origDelegateType);

            for (int i = 0; i < origParams.Length; i++)
                EmitLdarg(il, i);

            il.Emit(OpCodes.Callvirt, layerDelType.GetMethod("Invoke")!);
        }
        else
        {
            il.Emit(OpCodes.Ldc_I4, nextSlot);
            il.Emit(OpCodes.Call, GetSlotMethod);
            il.Emit(OpCodes.Castclass, origDelegateType);

            for (int i = 0; i < origParams.Length; i++)
                EmitLdarg(il, i);

            il.Emit(OpCodes.Call, detourMethod);
        }

        il.Emit(OpCodes.Ret);
        var built = dm.CreateDelegate(origDelegateType);
        RuntimeHelpers.PrepareDelegate(built);
        return built;
    }

    private static Type BuildDetourInvokeDelegateType(Type origDelegateType, ParameterInfo[] origParams, Type retType)
    {
        var all = new Type[origParams.Length + 1];
        all[0] = origDelegateType;
        for (int i = 0; i < origParams.Length; i++)
            all[i + 1] = origParams[i].ParameterType;

        if (retType == typeof(void))
            return Expression.GetActionType(all);

        var funcArgs = new Type[all.Length + 1];
        Array.Copy(all, funcArgs, all.Length);
        funcArgs[all.Length] = retType;
        return Expression.GetFuncType(funcArgs);
    }

    private static void EmitHookInvocation(
        ILGenerator il,
        MethodHookEntry entry,
        MethodBase target,
        ParameterInfo[] targetParams,
        bool hasThis,
        int argOffset,
        LocalBuilder? resultLocal,
        LocalBuilder? exceptionLocal,
        List<object> keepAlive)
    {
        MethodInfo hook = entry.Handler;
        ParameterInfo[] hookParams = hook.GetParameters();

        int closureSlot = -1;
        Type? closureDelType = null;
        if (!hook.IsStatic || !IsPubliclyCallable(hook))
        {
            Delegate del = entry.OriginalDelegate is { } origDel && IsPublicType(origDel.GetType())
                ? origDel
                : CreateDelegateForMethod(hook, entry.DelegateTarget);
            closureSlot = OxideRuntimeSlots.Register(del);
            closureDelType = del.GetType();
            keepAlive.Add(del);

            il.Emit(OpCodes.Ldc_I4, closureSlot);
            il.Emit(OpCodes.Call, GetSlotMethod);
            il.Emit(OpCodes.Castclass, closureDelType);
        }

        int positionalCursor = 0;
        bool consumedInstancePositional = false;

        for (int i = 0; i < hookParams.Length; i++)
        {
            ParameterInfo hp = hookParams[i];
            string pName = hp.Name ?? string.Empty;
            Type pType = hp.ParameterType;

            if (pName == "__instance")
            {
                if (!hasThis)
                    throw new InvalidOperationException($"Hook {hook.Name} requests __instance on static {target.Name}");
                EmitLdarg(il, 0);
                continue;
            }

            if (pName == "__result")
            {
                if (resultLocal is null)
                    throw new InvalidOperationException($"Hook {hook.Name} requests __result on void {target.Name}");
                il.Emit(pType.IsByRef ? OpCodes.Ldloca : OpCodes.Ldloc, resultLocal);
                continue;
            }

            if (pName == "__exception")
            {
                if (exceptionLocal is null)
                    il.Emit(OpCodes.Ldnull);
                else
                    il.Emit(pType.IsByRef ? OpCodes.Ldloca : OpCodes.Ldloc, exceptionLocal);
                continue;
            }

            if (pName == "__originalMethod")
            {
                if (target is MethodInfo mi) il.Emit(OpCodes.Ldtoken, mi);
                else if (target is ConstructorInfo ci) il.Emit(OpCodes.Ldtoken, ci);

                if (target.DeclaringType is { IsGenericType: true } genDecl)
                {
                    il.Emit(OpCodes.Ldtoken, genDecl);
                    il.Emit(OpCodes.Call, typeof(MethodBase).GetMethod(
                        nameof(MethodBase.GetMethodFromHandle),
                        new[] { typeof(RuntimeMethodHandle), typeof(RuntimeTypeHandle) })!);
                }
                else
                {
                    il.Emit(OpCodes.Call, typeof(MethodBase).GetMethod(
                        nameof(MethodBase.GetMethodFromHandle),
                        new[] { typeof(RuntimeMethodHandle) })!);
                }
                continue;
            }

            int matchedTargetIdx = -1;
            for (int t = 0; t < targetParams.Length; t++)
            {
                if (string.Equals(targetParams[t].Name, pName, StringComparison.Ordinal))
                {
                    matchedTargetIdx = t;
                    break;
                }
            }

            if (matchedTargetIdx >= 0)
            {
                EmitTargetArgForHook(il, argOffset + matchedTargetIdx, targetParams[matchedTargetIdx].ParameterType, pType);
                continue;
            }

            if (i == 0 && hasThis && !consumedInstancePositional &&
                (pType == target.DeclaringType || (target.DeclaringType!.IsValueType && pType == target.DeclaringType.MakeByRefType())))
            {
                consumedInstancePositional = true;
                EmitLdarg(il, 0);
                continue;
            }

            if (exceptionLocal is not null && (pType == typeof(Exception) || pType == typeof(Exception).MakeByRefType()))
            {
                il.Emit(pType.IsByRef ? OpCodes.Ldloca : OpCodes.Ldloc, exceptionLocal);
                continue;
            }

            if (positionalCursor < targetParams.Length)
            {
                EmitTargetArgForHook(il, argOffset + positionalCursor, targetParams[positionalCursor].ParameterType, pType);
                positionalCursor++;
                continue;
            }

            throw new InvalidOperationException($"Cannot bind parameter '{pName}' ({pType.Name}) of {hook.Name} to {target.Name}");
        }

        if (closureSlot >= 0 && closureDelType is not null)
            il.Emit(OpCodes.Callvirt, closureDelType.GetMethod("Invoke")!);
        else
            il.Emit(OpCodes.Call, hook);
    }

    private static void EmitTargetArgForHook(ILGenerator il, int argIndex, Type targetParamType, Type hookParamType)
    {
        if (hookParamType.IsByRef && !targetParamType.IsByRef)
        {
            EmitLdarga(il, argIndex);
        }
        else if (!hookParamType.IsByRef && targetParamType.IsByRef)
        {
            EmitLdarg(il, argIndex);
            il.Emit(OpCodes.Ldobj, targetParamType.GetElementType()!);
        }
        else
        {
            EmitLdarg(il, argIndex);
        }
    }

    private static bool IsPublicType(Type t)
    {
        if (t.IsGenericType)
        {
            foreach (var ga in t.GetGenericArguments())
            {
                if (!IsPublicType(ga))
                    return false;
            }
        }
        if (t.IsNested)
            return t.IsNestedPublic && (t.DeclaringType is null || IsPublicType(t.DeclaringType));
        return t.IsPublic;
    }

    private static bool IsPubliclyCallable(MethodInfo m)
    {
        if (!m.IsPublic)
            return false;
        for (Type? t = m.DeclaringType; t is not null; t = t.DeclaringType)
        {
            if (!t.IsPublic && !t.IsNestedPublic)
                return false;
        }
        return true;
    }

    private static Delegate CreateDelegateForMethod(MethodInfo method, object? target)
    {
        var ps = method.GetParameters();
        bool hasByRef = false;
        for (int i = 0; i < ps.Length; i++)
        {
            if (ps[i].ParameterType.IsByRef)
            {
                hasByRef = true;
                break;
            }
        }

        Type delType;
        if (!hasByRef)
        {
            var types = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                types[i] = ps[i].ParameterType;

            if (method.ReturnType == typeof(void))
            {
                delType = Expression.GetActionType(types);
            }
            else
            {
                var funcTypes = new Type[ps.Length + 1];
                Array.Copy(types, funcTypes, ps.Length);
                funcTypes[ps.Length] = method.ReturnType;
                delType = Expression.GetFuncType(funcTypes);
            }
        }
        else
        {
            int id = Interlocked.Increment(ref nextTypeId);
            TypeBuilder dtb = DynamicModule.DefineType(
                $"Oxide_HookDel_{id}",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.AutoClass,
                typeof(MulticastDelegate));
            dtb.DefineConstructor(
                MethodAttributes.RTSpecialName | MethodAttributes.HideBySig | MethodAttributes.Public,
                CallingConventions.Standard,
                new[] { typeof(object), typeof(IntPtr) })
                .SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);

            var paramTypes = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++)
                paramTypes[i] = ps[i].ParameterType;

            dtb.DefineMethod(
                "Invoke",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
                method.ReturnType,
                paramTypes)
                .SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);

            delType = dtb.CreateType()!;
        }

        var del = Delegate.CreateDelegate(delType, target, method);
        RuntimeHelpers.PrepareDelegate(del);
        return del;
    }

    internal static Type GetReturnType(MethodBase method) =>
        method is MethodInfo mi ? mi.ReturnType : typeof(void);

    internal static bool IsHiddenReturnBuffer(Type t)
    {
        if (!t.IsValueType || t == typeof(void) || t.IsPrimitive || t.IsEnum)
            return false;

        int size = GetManagedStructSize(t);
        return size != 1 && size != 2 && size != 4 && size != 8;
    }

    private static int GetManagedStructSize(Type t)
    {
        try
        {
            return (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(t).Invoke(null, null)!;
        }
        catch
        {
            return Marshal.SizeOf(t);
        }
    }

    private static void EmitLdarg(ILGenerator il, int index)
    {
        switch (index)
        {
            case 0: il.Emit(OpCodes.Ldarg_0); break;
            case 1: il.Emit(OpCodes.Ldarg_1); break;
            case 2: il.Emit(OpCodes.Ldarg_2); break;
            case 3: il.Emit(OpCodes.Ldarg_3); break;
            default:
                if (index <= byte.MaxValue) il.Emit(OpCodes.Ldarg_S, (byte)index);
                else il.Emit(OpCodes.Ldarg, index);
                break;
        }
    }

    private static void EmitLdarga(ILGenerator il, int index)
    {
        if (index <= byte.MaxValue) il.Emit(OpCodes.Ldarga_S, (byte)index);
        else il.Emit(OpCodes.Ldarga, index);
    }

    private static void EmitIntPtr(ILGenerator il, IntPtr ptr)
    {
        if (IntPtr.Size == 8)
        {
            il.Emit(OpCodes.Ldc_I8, ptr.ToInt64());
            il.Emit(OpCodes.Conv_I);
        }
        else
        {
            il.Emit(OpCodes.Ldc_I4, ptr.ToInt32());
            il.Emit(OpCodes.Conv_I);
        }
    }
}
