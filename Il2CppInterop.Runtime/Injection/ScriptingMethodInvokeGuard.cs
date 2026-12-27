using System;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Injection.Hooks;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection;

/// <summary>
/// Android only: makes Unity's <c>scripting_method_invoke</c> return null for a null (stripped) method instead of crashing.
/// </summary>
public static class ScriptingMethodInvokeGuard
{
    // Must not use InjectorHelpers: its static constructor needs Il2Cppmscorlib, which may not be generated yet
    private static readonly object s_Lock = new();
    private static ScriptingMethodInvoke_Hook? s_Hook;

    /// <summary>
    /// Installs the guard once libunity.so is loaded. Works before <c>Il2CppInteropRuntime.Create</c> and without any
    /// interop assemblies. Does nothing if it's already installed; otherwise class injection installs it later.
    /// </summary>
    /// <param name="detourProvider">Creates the detour, which stays in place for the life of the process.</param>
    /// <param name="logger">Where to log; defaults to the runtime's logger, which is silent until the runtime is created.</param>
    /// <returns>Whether the guard is installed.</returns>
    public static bool Install(IDetourProvider detourProvider, ILogger? logger = null)
    {
        if (detourProvider == null) throw new ArgumentNullException(nameof(detourProvider));

        lock (s_Lock)
        {
            if (s_Hook != null) return true;

            try
            {
                var hook = new ScriptingMethodInvoke_Hook(detourProvider, logger);
                hook.ApplyHook();
                if (hook.IsApplied) s_Hook = hook;
            }
            catch (Exception e)
            {
                (logger ?? Logger.Instance).LogWarning(e, "Couldn't hook scripting_method_invoke");
            }

            return s_Hook != null;
        }
    }
}
