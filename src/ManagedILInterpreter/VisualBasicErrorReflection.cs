#if NETSTANDARD2_0 || MANAGEDIL_REFLECTION_COMPAT
using System;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace ManagedILInterpreter
{
    // Host-side only: no guest-supplied type or member names reach this lookup.
    internal static class VisualBasicErrorReflection
    {
        private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;

        // Resolve lazily so a missing VB implementation does not stop unrelated guests.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, Members> Cache = new();

        private sealed class Members(Type type)
        {
            internal readonly Lazy<ConstructorInfo> Constructor = new(() =>
                type.GetConstructor(Instance, null, Type.EmptyTypes, null) ??
                throw new MissingMethodException(type.FullName, ".ctor"));
            internal readonly Lazy<MethodInfo> Capture = new(() =>
                Find(type, "CaptureException", Instance, typeof(Exception)));
            internal readonly Lazy<MethodInfo> CaptureWithLine = new(() =>
                Find(type, "CaptureException", Instance, typeof(Exception), typeof(int)));
            internal readonly Lazy<MethodInfo> CreateError = new(() =>
                Find(type, "CreateException", Instance, typeof(int), typeof(string)));
            internal readonly Lazy<MethodInfo> ErrorMessage = new(() =>
                Find(type.Assembly.GetType("System.SR", throwOnError: true)!, "GetResourceString", Static,
                    typeof(string), typeof(string)));
        }

        private static Members For(Type type) => Cache.GetValue(type, static t => new Members(t));

        internal static object CreateState(Type type)
        {
            try { return For(type).Constructor.Value.Invoke(Array.Empty<object>()); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        internal static void Capture(object state, Exception? cause) =>
            Call(For(state.GetType()).Capture.Value, state, cause);

        internal static void Capture(object state, Exception? cause, int line) =>
            Call(For(state.GetType()).CaptureWithLine.Value, state, cause, line);

        internal static Exception CreateError(object state, int number, string? message) =>
            (Exception)Call(For(state.GetType()).CreateError.Value, state, number, message)!;

        internal static string? ErrorMessage(Type type, string key, string fallback) =>
            (string?)Call(For(type).ErrorMessage.Value, null, key, fallback);

        private static MethodInfo Find(Type type, string name, BindingFlags flags, params Type[] types) =>
            type.GetMethod(name, flags, null, types, null) ?? throw new MissingMethodException(type.FullName, name);

        private static object? Call(MethodInfo method, object? target, params object?[] args)
        {
            try { return method.Invoke(target, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
#endif
