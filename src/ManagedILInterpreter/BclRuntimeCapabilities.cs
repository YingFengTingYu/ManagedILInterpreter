using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal bool HasExecutionStack => depth < limits.MaximumCallDepth - 1 && PortableHostUtilities.TryEnsureSufficientExecutionStack();

        internal void CheckHostStack()
        {
            if (!PortableHostUtilities.TryEnsureSufficientExecutionStack())
            {
                throw new VmLimitException($"Managed mod reached the host execution stack limit at guest call depth {depth}.");
            }
        }
    }

    internal static partial class ManagedBcl
    {
        private static bool IsRuntimeIdentityHash(MethodReference method) => method.Name == "GetHashCode" && !method.HasThis &&
            CapabilityType(method.DeclaringType, "System.Runtime.CompilerServices.RuntimeHelpers") &&
            method.FullName == "System.Int32 System.Runtime.CompilerServices.RuntimeHelpers::GetHashCode(System.Object)" && ValidScalarSignature(method);

        private static bool CapabilityType(TypeReference type, string name, string? facade = null)
        {
            if (type.FullName != name || type is TypeSpecification)
            {
                return false;
            }

            var scope = PackageAssemblies.Scope(type);
            return (scope.Name is "System.Runtime" or "System.Private.CoreLib" or "mscorlib" or "netstandard" || scope.Name == facade)
                && PackageAssemblies.IsFramework(scope);
        }

        private static bool ThreadDelegateType(TypeReference type) =>
            type.FullName is "System.Threading.ThreadStart" or "System.Threading.ParameterizedThreadStart" &&
            CapabilityType(type, type.FullName, "System.Threading.Thread");

        private static bool IsWaitCallback(TypeReference type) =>
            CapabilityType(type, "System.Threading.WaitCallback", "System.Threading.ThreadPool");

        private static bool IsThreadDelegateConstructor(MethodReference method) =>
            (ThreadDelegateType(method.DeclaringType) || IsWaitCallback(method.DeclaringType)) && method.Name == ".ctor" && method.HasThis && !method.ExplicitThis &&
            method.CallingConvention == MethodCallingConvention.Default && method is not MethodSpecification && !method.HasGenericParameters &&
            CapabilityType(method.ReturnType, "System.Void") && method.Parameters is [var target, var pointer] &&
            CapabilityType(target.ParameterType, "System.Object") && CapabilityType(pointer.ParameterType, "System.IntPtr");

        internal static bool IsRuntimeCapabilityCall(MethodReference method)
        {
            if (method.ExplicitThis)
            {
                return false;
            }

            if (method is GenericInstanceMethod generic)
            {
                if (method.Name == "QueueUserWorkItem" && !method.HasThis && method.CallingConvention == MethodCallingConvention.Generic &&
                    generic.ElementMethod.GenericParameters.Count == 1 && generic.GenericArguments.Count == 1 &&
                    CapabilityType(method.DeclaringType, "System.Threading.ThreadPool", "System.Threading.ThreadPool") &&
                    CapabilityType(method.ReturnType, "System.Boolean") && method.Parameters is [var callback, var state, var local])
                {
                    return (state.ParameterType is GenericParameter { Type: GenericParameterType.Method, Position: 0 } ||
                            Matches(state.ParameterType, generic.GenericArguments[0])) &&
                        IsFrameworkGeneric(callback.ParameterType, "System.Action`1", state.ParameterType) &&
                        CapabilityType(local.ParameterType, "System.Boolean");
                }
                if (method.Name != "SkipInit" || method.HasThis || method.CallingConvention != MethodCallingConvention.Generic ||
                    !CapabilityType(method.DeclaringType, "System.Runtime.CompilerServices.Unsafe", "System.Runtime.CompilerServices.Unsafe") ||
                    !CapabilityType(method.ReturnType, "System.Void") || generic.ElementMethod.GenericParameters.Count != 1 ||
                    generic.GenericArguments.Count != 1 || method.Parameters is not [{ ParameterType: ByReferenceType address }])
                {
                    return false;
                }

                return address.ElementType is GenericParameter { Type: GenericParameterType.Method, Position: 0 } parameter &&
                                    parameter.Owner == generic.ElementMethod;
            }
            if (method.CallingConvention != MethodCallingConvention.Default || method is MethodSpecification || method.HasGenericParameters)
            {
                return false;
            }

            var type = method.DeclaringType;
            var name = method.Name;
            if (!method.HasThis && name == "Assert" && CapabilityType(type, "System.Diagnostics.Debug", "System.Diagnostics.Debug") &&
                CapabilityType(method.ReturnType, "System.Void") && method.Parameters.Count is >= 1 and <= 3 &&
                CapabilityType(method.Parameters[0].ParameterType, "System.Boolean") &&
                method.Parameters.Skip(1).All(p => CapabilityType(p.ParameterType, "System.String")))
            {
                return true;
            }
            if (!method.HasThis && CapabilityType(type, "System.Runtime.InteropServices.Marshal", "System.Runtime.InteropServices"))
            {
                return method.Parameters.All(p => CapabilityType(p.ParameterType, "System.Object")) && name switch
                {
                    "IsComObject" => method.Parameters.Count == 1 && CapabilityType(method.ReturnType, "System.Boolean"),
                    "GetComObjectData" => method.Parameters.Count == 2 && CapabilityType(method.ReturnType, "System.Object"),
                    "SetComObjectData" => method.Parameters.Count == 3 && CapabilityType(method.ReturnType, "System.Boolean"),
                    _ => false
                };
            }
            if (!method.HasThis && name == "QueueUserWorkItem" &&
                CapabilityType(type, "System.Threading.ThreadPool", "System.Threading.ThreadPool") &&
                CapabilityType(method.ReturnType, "System.Boolean") && method.Parameters.Count is 1 or 2 &&
                IsWaitCallback(method.Parameters[0].ParameterType) &&
                (method.Parameters.Count == 1 || CapabilityType(method.Parameters[1].ParameterType, "System.Object")))
            {
                return true;
            }
            if (method.HasThis && !method.HasParameters && name == "get_ExceptionState" &&
                CapabilityType(type, "System.Threading.ThreadAbortException", "System.Threading.Thread") &&
                CapabilityType(method.ReturnType, "System.Object"))
            {
                return true;
            }
            if (!method.HasThis && !method.HasParameters && name == "ResetAbort" &&
                CapabilityType(type, "System.Threading.Thread", "System.Threading.Thread") &&
                CapabilityType(method.ReturnType, "System.Void"))
            {
                return true;
            }
            if (method.HasThis && CapabilityType(method.ReturnType, "System.Void"))
            {
                if (IsThreadDelegateConstructor(method))
                {
                    return true;
                }

                if (!CapabilityType(type, "System.Threading.Thread", "System.Threading.Thread"))
                {
                    return false;
                }

                if (name == ".ctor")
                {
                    return method.Parameters is [var entry] && ThreadDelegateType(entry.ParameterType);
                }

                return name == "Start" && (method.Parameters.Count == 0 || method.Parameters is [var state] && CapabilityType(state.ParameterType, "System.Object"));
            }
            if (method.HasThis)
            {
                return false;
            }

            if (CapabilityType(type, "System.Runtime.CompilerServices.RuntimeHelpers"))
            {
                if (name == "PrepareMethod")
                {
                    return CapabilityType(method.ReturnType, "System.Void") &&
                    method.Parameters is [var handle] && CapabilityType(handle.ParameterType, "System.RuntimeMethodHandle");
                }

                return method.Parameters.Count == 0 && (name == "EnsureSufficientExecutionStack" && CapabilityType(method.ReturnType, "System.Void") ||
                                    name == "TryEnsureSufficientExecutionStack" && CapabilityType(method.ReturnType, "System.Boolean"));
            }
            if (method.HasParameters || !CapabilityType(method.ReturnType, "System.Boolean"))
            {
                return false;
            }

            return type.FullName switch
            {
                "System.Runtime.CompilerServices.RuntimeFeature" => name is "get_IsDynamicCodeCompiled" or "get_IsDynamicCodeSupported" &&
                    CapabilityType(type, type.FullName),
                "System.Runtime.Intrinsics.X86.Sse2" or "System.Runtime.Intrinsics.X86.Sse2/X64" => name == "get_IsSupported" &&
                    CapabilityType(type, type.FullName, "System.Runtime.Intrinsics"),
                "System.Runtime.Intrinsics.X86.X86Base" or "System.Runtime.Intrinsics.X86.X86Base/X64" =>
                    name == "get_IsSupported" && CapabilityType(type, type.FullName, "System.Runtime.Intrinsics") &&
                    FrameworkTypeDefinition(type) is { Module.Assembly.Name.Name: "System.Private.CoreLib" },
                "System.Runtime.Intrinsics.Vector64" or "System.Runtime.Intrinsics.Vector128" or
                "System.Runtime.Intrinsics.Vector256" or "System.Runtime.Intrinsics.Vector512" => name == "get_IsHardwareAccelerated" &&
                    CapabilityType(type, type.FullName, "System.Runtime.Intrinsics"),
                "System.Numerics.Vector" => name == "get_IsHardwareAccelerated" && CapabilityType(type, type.FullName, "System.Numerics.Vectors"),
                _ => false
            };
        }

        private static bool TryRuntimeCapability(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result)
        {
            result = null;
            if (!IsRuntimeCapabilityCall(method))
            {
                return false;
            }

            switch (method.Name)
            {
                case ".ctor" when construct && IsThreadDelegateConstructor(method):
                    return false; // TryDelegate constructs the ordinary guest delegate.
                case ".ctor" when construct:
                    PortableHostGuards.ThrowIfNull(args[0], "start");
                    if (args[0] is not BclDelegate entry || !Matches(entry.Type, method.Parameters[0].ParameterType))
                    {
                        throw new ArgumentException("Expected a guest thread-start delegate.");
                    }

                    result = vm.NewWorker(entry);
                    return true;
                case "Start" when target is GuestThreadInfo:
                    throw new PlatformNotSupportedException("The mod interpreter runs on a single thread.");
                case "ResetAbort":
                    throw new PlatformNotSupportedException("Thread abort is unavailable in the mod interpreter.");
                case "Assert": return true; // A detached guest cannot open a host assertion dialog or terminate the player.
                case "QueueUserWorkItem":
                    PortableHostGuards.ThrowIfNull(args[0], "callBack");
                    var callback = (BclDelegate)args[0]!;
                    object? state = args.Length >= 2 ? args[1] : null;
                    vm.EnqueueWork(() => InvokeDelegate(vm, callback, [state]), preferLocal: args.Length == 3 && args[2] is true);
                    result = true;
                    return true;
                case "IsComObject":
                    PortableHostGuards.ThrowIfNull(args[0], "o");
                    result = false; // The guest value model has no COM object representation.
                    return true;
                case "GetComObjectData" or "SetComObjectData":
                    if (!PortableHostPlatform.IsWindows()) throw new PlatformNotSupportedException();
                    PortableHostGuards.ThrowIfNull(args[0], "obj");
                    PortableHostGuards.ThrowIfNull(args[1], "key");
                    throw new ArgumentException("The object's type must be __ComObject or derived from __ComObject.", "obj");
                case "get_ExceptionState" when target is ThreadAbortException aborted:
                    result = aborted.ExceptionState;
                    return true;
                case "SkipInit" when args is [VmReference]:
                    return true; // A managed reference stays unchanged, including an existing value.
                case "PrepareMethod":
                    if (!(args is [GuestMethodHandle { Method: not null }] || args is [MethodReference token] &&
                          vm.MetadataMethod(token, GenericContext.For(token.DeclaringType)) != null))
                    {
                        throw new ArgumentException("Expected a guest method handle.");
                    }

                    return true; // The interpreter reads IL on invocation. Preparation must not run a type initializer.
                case "EnsureSufficientExecutionStack":
                    if (!vm.HasExecutionStack)
                    {
                        throw new InsufficientExecutionStackException();
                    }

                    return true;
                case "TryEnsureSufficientExecutionStack": result = vm.HasExecutionStack; return true;
                case "get_IsDynamicCodeCompiled" or "get_IsDynamicCodeSupported" or "get_IsHardwareAccelerated" or "get_IsSupported":
                    result = false;
                    return true;
                default: return false;
            }
        }
    }
}
