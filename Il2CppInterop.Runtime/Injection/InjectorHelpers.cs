using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Extensions;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Injection.Hooks;
using Il2CppInterop.Runtime.Injection.NativeAnalysis;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Assembly;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.FieldInfo;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Image;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.MethodInfo;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection
{
    internal static unsafe class InjectorHelpers
    {
        internal static Assembly Il2CppMscorlib = typeof(Il2CppSystem.Type).Assembly;
        internal static INativeAssemblyStruct InjectedAssembly;
        internal static INativeImageStruct InjectedImage;

        private static readonly string[] s_ModuleNames = { "GameAssembly.dll", "GameAssembly.dylib", "GameAssembly.so", "UserAssembly.dll", "libil2cpp.so" };
        private static readonly Lazy<ProcessModule> s_Il2CppModule = new(FindIl2CppModule);
        private static readonly Lazy<Arm64Il2CppLocator> s_Arm64Locator = new(CreateArm64Locator);

        internal static ProcessModule Il2CppModule => s_Il2CppModule.Value;
        internal static IntPtr Il2CppHandle => Il2CppNativeLibrary.Handle;

        internal static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        internal static Arm64Il2CppLocator Arm64Locator => s_Arm64Locator.Value;

        internal static int MinimumPatchSize =>
            Il2CppInteropRuntime.Instance.DetourProvider is INativeDetourProvider provider
                ? provider.MinimumPatchSize
                : Arm64Il2CppLocator.DefaultMinimumPatchSize;

        // On Linux and Android, searching modules by name could lead to multiple results for the same library, this checks a different way.
        private static ProcessModule FindIl2CppModule()
        {
            var modules = Process.GetCurrentProcess().Modules.OfType<ProcessModule>().ToList();
            if (TryGetIl2CppExport(nameof(IL2CPP.il2cpp_class_from_name), out var anchor))
            {
                var containing = modules.FirstOrDefault(m =>
                    (ulong)anchor >= (ulong)m.BaseAddress && (ulong)anchor - (ulong)m.BaseAddress < (ulong)m.ModuleMemorySize);
                if (containing != null)
                    return containing;
            }

            return modules
                .Where(x => x.ModuleName != null && s_ModuleNames.Any(name => string.Equals(x.ModuleName, name, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => (ulong)x.BaseAddress)
                .FirstOrDefault()
                ?? throw new DllNotFoundException("Couldn't find the IL2CPP module in the process module list");
        }

        private static Arm64Il2CppLocator CreateArm64Locator()
        {
            var anchor = GetIl2CppExport(nameof(IL2CPP.il2cpp_class_from_name));
            if (!UnixModuleInfo.TryGetImageBase(anchor, out var imageBase))
                throw new DllNotFoundException($"Couldn't find the image containing the IL2CPP export at 0x{anchor:X}");

            ElfImage image;
            try
            {
                image = ElfImage.FromLoadedModule(imageBase);
            }
            catch (BadImageFormatException e)
            {
                throw new PlatformNotSupportedException(
                    "Locating IL2CPP internals on ARM64 is only supported for ELF images (Android and Linux)", e);
            }

            Logger.Instance.LogTrace("IL2CPP image at 0x{ImageBase}, load bias 0x{LoadBias}", imageBase.ToInt64().ToString("X"), image.LoadBias.ToString("X"));

            return new Arm64Il2CppLocator(
                image,
                name => TryGetIl2CppExport(name, out var address) ? (ulong)address : 0,
                message => Logger.Instance.LogTrace("[ARM64] {Message}", message),
                minimumPatchSize: MinimumPatchSize);
        }

        internal static readonly Dictionary<Type, OpCode> StIndOpcodes = new()
        {
            [typeof(byte)] = OpCodes.Stind_I1,
            [typeof(sbyte)] = OpCodes.Stind_I1,
            [typeof(bool)] = OpCodes.Stind_I1,
            [typeof(short)] = OpCodes.Stind_I2,
            [typeof(ushort)] = OpCodes.Stind_I2,
            [typeof(int)] = OpCodes.Stind_I4,
            [typeof(uint)] = OpCodes.Stind_I4,
            [typeof(long)] = OpCodes.Stind_I8,
            [typeof(ulong)] = OpCodes.Stind_I8,
            [typeof(float)] = OpCodes.Stind_R4,
            [typeof(double)] = OpCodes.Stind_R8
        };

        private static void CreateInjectedAssembly()
        {
            InjectedAssembly = UnityVersionHandler.NewAssembly();
            InjectedImage = UnityVersionHandler.NewImage();

            InjectedAssembly.Name.Name = Marshal.StringToCoTaskMemUTF8("InjectedMonoTypes");

            InjectedImage.Assembly = InjectedAssembly.AssemblyPointer;
            InjectedImage.Dynamic = 1;
            InjectedImage.Name = InjectedAssembly.Name.Name;
            if (InjectedImage.HasNameNoExt)
                InjectedImage.NameNoExt = InjectedAssembly.Name.Name;
        }

        private static readonly GenericMethod_GetMethod_Hook GenericMethodGetMethodHook = new();
        private static readonly GenericMethod_GetMethod_Unity6_Hook GenericMethodGetMethodHook_Unity6 = new();
        private static readonly MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook GetTypeInfoFromTypeDefinitionIndexHook = new();
        private static readonly Class_GetFieldDefaultValue_Hook GetFieldDefaultValueHook = new();
        private static readonly Class_FromIl2CppType_Hook FromIl2CppTypeHook = new();
        private static readonly Class_FromName_Hook FromNameHook = new();
        private static readonly ScriptingMethodInvoke_Hook ScriptingMethodInvokeHook = new();
        internal static void Setup()
        {
            if (InjectedAssembly == null) CreateInjectedAssembly();
            // On ARM64 the version taking an Il2CppGenericMethod* is hooked for every Unity version
            if (Il2CppInteropRuntime.Instance.UnityVersion.Major >= 6000 && !IsArm64)
                GenericMethodGetMethodHook_Unity6.ApplyHook();
            else
                GenericMethodGetMethodHook.ApplyHook();
            GetTypeInfoFromTypeDefinitionIndexHook.ApplyHook();
            GetFieldDefaultValueHook.ApplyHook();
            ClassInit ??= FindClassInit();
            FromIl2CppTypeHook.ApplyHook();
            FromNameHook.ApplyHook();

            // Only required for Android apps that unstrip libunity.so
            if (OperatingSystem.IsAndroid())
                ScriptingMethodInvokeHook.ApplyHook();
        }

        internal static long CreateClassToken(IntPtr classPointer)
        {
            long newToken = Interlocked.Decrement(ref s_LastInjectedToken);
            s_InjectedClasses[newToken] = classPointer;
            return newToken;
        }

        internal static void AddTypeToLookup<T>(IntPtr typePointer) where T : class => AddTypeToLookup(typeof(T), typePointer);
        internal static void AddTypeToLookup(Type type, IntPtr typePointer)
        {
            string klass = type.Name;
            if (klass == null) return;
            string namespaze = type.Namespace ?? string.Empty;
            var attribute = Attribute.GetCustomAttribute(type, typeof(Il2CppInterop.Runtime.Attributes.ClassInjectionAssemblyTargetAttribute)) as Il2CppInterop.Runtime.Attributes.ClassInjectionAssemblyTargetAttribute;

            foreach (IntPtr image in (attribute is null) ? IL2CPP.GetIl2CppImages() : attribute.GetImagePointers())
            {
                s_ClassNameLookup.Add((namespaze, klass, image), typePointer);
            }
        }

        internal static IntPtr GetIl2CppExport(string name)
        {
            if (!TryGetIl2CppExport(name, out var address))
            {
                throw new NotSupportedException($"Couldn't find {name} in the IL2CPP module's exports");
            }

            return address;
        }

        internal static bool TryGetIl2CppExport(string name, out IntPtr address)
        {
            return NativeLibrary.TryGetExport(Il2CppHandle, name, out address);
        }

        internal static IntPtr GetIl2CppMethodPointer(MethodBase proxyMethod)
        {
            if (proxyMethod == null) return IntPtr.Zero;

            FieldInfo methodInfoPointerField = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(proxyMethod);
            if (methodInfoPointerField == null)
                throw new ArgumentException($"Couldn't find the generated method info pointer for {proxyMethod.Name}");

            // Il2CppClassPointerStore calls the static constructor for the type
            Il2CppClassPointerStore.GetNativeClassPointer(proxyMethod.DeclaringType);

            IntPtr methodInfoPointer = (IntPtr)methodInfoPointerField.GetValue(null);
            if (methodInfoPointer == IntPtr.Zero)
                throw new ArgumentException($"Generated method info pointer for {proxyMethod.Name} doesn't point to any il2cpp method info");
            INativeMethodInfoStruct methodInfo = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPointer);
            return methodInfo.MethodPointer;
        }

        private static long s_LastInjectedToken = -2;
        internal static readonly ConcurrentDictionary<long, IntPtr> s_InjectedClasses = new();
        /// <summary> (namespace, class, image) : class </summary>
        internal static readonly Dictionary<(string _namespace, string _class, IntPtr imagePtr), IntPtr> s_ClassNameLookup = new();

        #region Class::Init
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void d_ClassInit(Il2CppClass* klass);
        internal static d_ClassInit ClassInit;

        private static readonly MemoryUtils.SignatureDefinition[] s_ClassInitSignatures =
        {
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\xE8\x00\x00\x00\x00\x0F\xB7\x47\x28\x83",
                mask = "x????xxxxx",
                xref = true
            },
            new MemoryUtils.SignatureDefinition
            {
                pattern = "\xE8\x00\x00\x00\x00\x0F\xB7\x47\x48\x48",
                mask = "x????xxxxx",
                xref = true
            },
            new MemoryUtils.SignatureDefinition
            {
                // Unity 2022.3 x64 - call to Class::Init from il2cpp_class_has_references
                pattern = "\xE8\x00\x00\x00\x00\xF6\x83\x36\x01\x00\x00\x01\x74\x00\x0F\xB6\x83\x35\x01\x00\x00",
                mask = "x????xxxxxxxx?xxxxxxx",
                xref = true
            }
        };

        private static d_ClassInit FindClassInit()
        {
            static nint GetClassInitSubstitute()
            {
                if (TryGetIl2CppExport("mono_class_instance_size", out nint classInit))
                {
                    Logger.Instance.LogTrace("Picked mono_class_instance_size as a Class::Init substitute");
                    return classInit;
                }
                if (TryGetIl2CppExport("mono_class_setup_vtable", out classInit))
                {
                    Logger.Instance.LogTrace("Picked mono_class_setup_vtable as a Class::Init substitute");
                    return classInit;
                }
                if (TryGetIl2CppExport(nameof(IL2CPP.il2cpp_class_has_references), out classInit))
                {
                    Logger.Instance.LogTrace("Picked il2cpp_class_has_references as a Class::Init substitute");
                    return classInit;
                }

                Logger.Instance.LogTrace("GameAssembly.dll: 0x{Il2CppModuleAddress}", Il2CppModule.BaseAddress.ToInt64().ToString("X2"));
                throw new NotSupportedException("Failed to use signature for Class::Init and a substitute cannot be found, please create an issue and report your unity version & game");
            }

            // ARM64 requires special handling
            if (IsArm64)
                return Marshal.GetDelegateForFunctionPointer<d_ClassInit>((nint)Arm64Locator.FindClassInit());

            nint pClassInit = s_ClassInitSignatures
                .Select(s => MemoryUtils.FindSignatureInModule(Il2CppModule, s))
                .FirstOrDefault(p => p != 0);

            if (pClassInit == 0)
            {
                Logger.Instance.LogWarning("Class::Init signatures have been exhausted, using a substitute!");
                pClassInit = GetClassInitSubstitute();
            }

            Logger.Instance.LogTrace("Class::Init: 0x{PClassInitAddress}", pClassInit.ToString("X2"));

            return Marshal.GetDelegateForFunctionPointer<d_ClassInit>(pClassInit);
        }
        #endregion
    }
}
