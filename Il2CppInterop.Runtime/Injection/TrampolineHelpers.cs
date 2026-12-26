using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.InteropTypes;

namespace Il2CppInterop.Runtime.Injection;

internal static class TrampolineHelpers
{
    private static AssemblyBuilder _fixedStructAssembly;
    private static ModuleBuilder _fixedStructModuleBuilder;
    private static readonly Dictionary<int, Type> _fixedStructCache = new();
    private static int _delegateTypeCount;

    private static Type GetFixedSizeStructType(int size)
    {
        if (_fixedStructCache.TryGetValue(size, out var result))
        {
            return result;
        }

        _fixedStructAssembly ??= AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("FixedSizeStructAssembly"), AssemblyBuilderAccess.Run);
        _fixedStructModuleBuilder ??= _fixedStructAssembly.DefineDynamicModule("FixedSizeStructAssembly");

        var tb = _fixedStructModuleBuilder.DefineType($"IL2CPPDetour_FixedSizeStruct_{size}b", TypeAttributes.ExplicitLayout, typeof(ValueType), size);

        var type = tb.CreateType();
        return _fixedStructCache[size] = type;
    }

    /// <summary>Builds a cdecl delegate type. Unlike Harmony's DelegateTypeFactory, this supports the types from <see cref="NativeType"/>.</summary>
    internal static Type CreateDelegateType(Type returnType, Type[] parameterTypes)
    {
        _fixedStructAssembly ??= AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("FixedSizeStructAssembly"), AssemblyBuilderAccess.Run);
        _fixedStructModuleBuilder ??= _fixedStructAssembly.DefineDynamicModule("FixedSizeStructAssembly");

        var type = _fixedStructModuleBuilder.DefineType($"IL2CPPDetour_Delegate_{_delegateTypeCount++}", TypeAttributes.Sealed | TypeAttributes.Public, typeof(MulticastDelegate));
        type.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(UnmanagedFunctionPointerAttribute).GetConstructor(new[] { typeof(CallingConvention) })!,
            new object[] { CallingConvention.Cdecl }));

        type.DefineConstructor(
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.Public,
            CallingConventions.HasThis, new[] { typeof(object), typeof(IntPtr) })
            .SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        type.DefineMethod("Invoke",
            MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Public,
            CallingConventions.HasThis, returnType, parameterTypes)
            .SetImplementationFlags(MethodImplAttributes.CodeTypeMask);

        return type.CreateType();
    }

    /// <summary>
    /// True for structs that contain references: they're classes on the managed side, but passed by value in native code.
    /// </summary>
    internal static bool IsNonBlittableStruct(this Type managedType) =>
        managedType.IsSubclassOf(typeof(Il2CppSystem.ValueType)) && managedType != typeof(Il2CppSystem.Enum);

    /// <summary>Copies the struct out of the object, for passing it to native code by value.</summary>
    internal static unsafe TNative UnboxToNative<TNative>(Il2CppObjectBase value) where TNative : unmanaged
    {
        if (value == null)
            return default;

        var result = *(TNative*)IL2CPP.il2cpp_object_unbox(value.Pointer);
        GC.KeepAlive(value);
        return result;
    }

    internal static MethodInfo GetUnboxToNativeMethod(Type nativeType) =>
        typeof(TrampolineHelpers).GetMethod(nameof(UnboxToNative), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(nativeType);

    internal static Type NativeType(this Type managedType)
    {
        if (managedType.IsByRef)
        {
            var directType = managedType.GetElementType();

            // bool is byte in Il2Cpp, but int in CLR => force size to be correct
            if (directType == typeof(bool))
            {
                return typeof(byte).MakeByRefType();
            }

            if (directType == typeof(string) || directType.IsSubclassOf(typeof(Il2CppObjectBase)))
            {
                return typeof(IntPtr*);
            }
        }
        else if (managedType.IsNonBlittableStruct())
        {
            var classPointer = Il2CppClassPointerStore.GetNativeClassPointer(managedType);
            if (classPointer == IntPtr.Zero)
                return typeof(IntPtr);

            // Mirror the real field layout so the struct is passed and returned per the platform ABI (HFAs on ARM64,
            // SSE classes on System V x64); fall back to an opaque blob of the same size if it can't be mirrored.
            var mirror = NativeStructTypes.TryGetMirror(classPointer);
            if (mirror != null)
                return mirror;

            uint align = 0;
            var fixedSize = IL2CPP.il2cpp_class_value_size(classPointer, ref align);
            return GetFixedSizeStructType(fixedSize);
        }
        else if (managedType == typeof(string) || managedType.IsSubclassOf(typeof(Il2CppObjectBase))) // General reference type
        {
            return typeof(IntPtr);
        }
        else if (managedType == typeof(bool))
        {
            // bool is byte in Il2Cpp, but int in CLR => force size to be correct
            return typeof(byte);
        }

        return managedType;
    }
}
