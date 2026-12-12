using System;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal static partial class ManagedBcl
{
    internal static class PortableExceptionKinds
    {
        public static Exception Wrap(object? payload, ModuleDefinition module)
        {
#if NETSTANDARD2_0
            return new Wrapped(payload, module);
#else
            return new RuntimeWrappedException(payload!);
#endif
        }

        public static bool TryWrappedPayload(object? value, out object? payload)
        {
            if (value is RuntimeWrappedException native)
            {
                payload = native.WrappedException;
                return true;
            }
#if NETSTANDARD2_0
            if (value is Wrapped portable)
            {
                payload = portable.Payload;
                return true;
            }
#endif
            payload = null;
            return false;
        }

        public static Exception Ambiguous(string message, ModuleDefinition module)
        {
#if NETSTANDARD2_0
            return new AmbiguousError(message, module);
#else
            return new System.Runtime.AmbiguousImplementationException(message);
#endif
        }

        public static bool IsAmbiguous(object? value)
        {
#if NETSTANDARD2_0
            return value is AmbiguousError || NativeMatches(value, "System.Runtime.AmbiguousImplementationException");
#else
            return value is System.Runtime.AmbiguousImplementationException;
#endif
        }

        public static Exception Unreachable(ModuleDefinition module, string? message = null, Exception? inner = null)
        {
#if NETSTANDARD2_0
            return new UnreachableError(message, inner, module);
#else
            return new System.Diagnostics.UnreachableException(message, inner);
#endif
        }

        public static bool IsUnreachable(object? value)
        {
#if NETSTANDARD2_0
            return value is UnreachableError || NativeMatches(value, "System.Diagnostics.UnreachableException");
#else
            return value is System.Diagnostics.UnreachableException;
#endif
        }

#if NETSTANDARD2_0
        private static bool NativeMatches(object? value, string name) => value is Exception exception &&
            exception.GetType() is { } type && type.Assembly == typeof(Exception).Assembly && type.FullName == name;

        // Keep guest TypeReference identity without requiring host-private constructors or reflection metadata.
        private abstract class FrameworkError(string ns, string name, ModuleDefinition module, string message, Exception? inner)
            : Exception(message, inner), IFrameworkValue
        {
            public TypeReference Type { get; } = new(ns, name, module, module.TypeSystem.CoreLibrary);
            public override string ToString()
            {
                string text = base.ToString();
                string prefix = GetType().ToString();
                return text.StartsWith(prefix, StringComparison.Ordinal) ? Type.FullName + text.Substring(prefix.Length) : text;
            }
        }

        private sealed class Wrapped : FrameworkError
        {
            public Wrapped(object? payload, ModuleDefinition module) : base("System.Runtime.CompilerServices", "RuntimeWrappedException",
                module, "An object that does not derive from System.Exception has been wrapped in a RuntimeWrappedException.", null)
            {
                Payload = payload;
                HResult = unchecked((int)0x8013153E);
            }
            public object? Payload { get; }
        }

        private sealed class AmbiguousError : FrameworkError
        {
            public AmbiguousError(string message, ModuleDefinition module) : base("System.Runtime", "AmbiguousImplementationException",
                module, message, null)
            {
                HResult = unchecked((int)0x8013106A);
            }
        }

        private sealed class UnreachableError(string? message, Exception? inner, ModuleDefinition module)
            : FrameworkError("System.Diagnostics", "UnreachableException", module,
                message ?? "The program executed an instruction that was thought to be unreachable.", inner);
#endif
    }
}
