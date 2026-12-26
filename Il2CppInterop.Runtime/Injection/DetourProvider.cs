using System;
using Il2CppInterop.Runtime.Startup;

namespace Il2CppInterop.Runtime.Injection;

public interface IDetour : IDisposable
{
    nint Target { get; }
    nint Detour { get; }
    nint OriginalTrampoline { get; }

    void Apply();
    T GenerateTrampoline<T>() where T : Delegate;
}

public interface IDetourProvider
{
    IDetour Create<TDelegate>(nint original, TDelegate target) where TDelegate : Delegate;
}

/// <summary>
/// A provider that knows how few bytes it needs to patch. Other providers are assumed to need 16 on ARM64.
/// </summary>
public interface INativeDetourProvider : IDetourProvider
{
    /// <summary>Size in bytes of the smallest function this provider can detour.</summary>
    int MinimumPatchSize { get; }
}

internal static class Detour
{
    public static IDetour Apply<T>(nint original, T target, out T trampoline) where T : Delegate
    {
        var detour = Il2CppInteropRuntime.Instance.DetourProvider.Create(original, target);
        trampoline = detour.GenerateTrampoline<T>();
        detour.Apply();
        return detour;
    }
}
