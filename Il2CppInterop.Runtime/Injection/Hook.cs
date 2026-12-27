using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Startup;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection
{
    internal abstract class Hook<T> where T : Delegate
    {
        private bool _isApplied;
        private T _detour;
        private T _method;
        private T _original;
        private IDetour _appliedDetour;

        public T Original => _original;
        public bool IsApplied => _isApplied;

        protected virtual IDetourProvider DetourProvider => Il2CppInteropRuntime.Instance.DetourProvider;
        protected virtual ILogger Log => Logger.Instance;

        public abstract string TargetMethodName { get; }
        public abstract T GetDetour();
        public abstract IntPtr FindTargetMethod();

        public virtual void TargetMethodNotFound()
        {
            throw new Exception($"Required target method {TargetMethodName} not found");
        }

        public void ApplyHook()
        {
            if (_isApplied) return;

            var methodPtr = FindTargetMethod();

            if (methodPtr == IntPtr.Zero)
            {
                TargetMethodNotFound();
                return;
            }

            Log.LogTrace("{MethodName} found: 0x{MethodPtr}", TargetMethodName, methodPtr.ToInt64().ToString("X2"));

            _detour = GetDetour();
            _appliedDetour = Detour.Apply(DetourProvider, methodPtr, _detour, out _original);
            _method = Marshal.GetDelegateForFunctionPointer<T>(methodPtr);
            _isApplied = true;
        }
    }
}
