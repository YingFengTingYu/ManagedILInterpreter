using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
using RuntimeErrObject = ManagedILInterpreter.PortableVisualBasicError;
#else
using RuntimeErrObject = Microsoft.VisualBasic.ErrObject;
using Microsoft.VisualBasic;
#endif
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal ManagedBcl.VisualBasicError? ProjectError;
    }

    internal static partial class ManagedBcl
    {
        internal sealed class VisualBasicError(TypeReference type) : IFrameworkValue
        {
            public TypeReference Type { get; } = type;
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
            internal RuntimeErrObject Value { get; } = new();
#else
            internal RuntimeErrObject Value { get; } = NewError();
#endif
            private GuestObject? capturedGuest;

            // Information.Err() belongs to the host thread. Use the VB runtime's instance
            // operations on an ErrObject owned by this single-threaded mod instead.
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
            // The owned portable state does not require host private VB members.
#elif MANAGEDIL_REFLECTION_COMPAT
            private static RuntimeErrObject NewError() => (RuntimeErrObject)VisualBasicErrorReflection.CreateState(typeof(RuntimeErrObject));
            private static void CaptureError(RuntimeErrObject state, Exception? cause) =>
                VisualBasicErrorReflection.Capture(state, cause);
            private static void CaptureError(RuntimeErrObject state, Exception? cause, int line) =>
                VisualBasicErrorReflection.Capture(state, cause, line);
            private static Exception CreateError(RuntimeErrObject state, int number, string? message) =>
                VisualBasicErrorReflection.CreateError(state, number, message);
            private static string? ErrorMessage(object? _, string key, string fallback) =>
                VisualBasicErrorReflection.ErrorMessage(typeof(RuntimeErrObject), key, fallback);
#else
            [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
            private static extern RuntimeErrObject NewError();
            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CaptureException")]
            private static extern void CaptureError(RuntimeErrObject state, Exception? cause);
            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CaptureException")]
            private static extern void CaptureError(RuntimeErrObject state, Exception? cause, int line);
            [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CreateException")]
            private static extern Exception CreateError(RuntimeErrObject state, int number, string? message);
            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetResourceString")]
            private static extern string? ErrorMessage([UnsafeAccessorType("System.SR, Microsoft.VisualBasic.Core")] object? resources,
                string key, string fallback);
#endif

            internal object? Exception => (object?)capturedGuest ?? Value.GetException();

            internal void Clear()
            {
                Value.Clear();
                capturedGuest = null;
            }

            internal void Capture(ManagedVm vm, object? value, int? line)
            {
                var cause = value is GuestObject guest ? ReferenceEquals(guest, capturedGuest) ? Value.GetException() :
                    new VisualBasicGuestError(vm, guest).AsException() : AsException(value);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
                Value.Capture(cause, line);
#else
                if (line.HasValue) CaptureError(Value, cause, line.Value);
                else CaptureError(Value, cause);
#endif
                capturedGuest = value as GuestObject;
            }

            internal Exception Create(int number)
            {
                Clear();
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
                return Value.Create(number);
#else
                Value.Number = number;
                string key = "ID" + Microsoft.VisualBasic.CompilerServices.Conversions.ToString(Value.Number);
                return CreateError(Value, number, ErrorMessage(null, key, key));
#endif
            }
        }

        // VB reads exception properties lazily and caches them on ErrObject. A guest override
        // must run at that read, including if it changes state or throws in turn.
        private sealed class VisualBasicGuestError(ManagedVm vm, GuestObject guest)
        {
            private string? Read(string getter)
            {
                var module = guest.Type.Module;
                var owner = new TypeReference("System", "Exception", module, module.TypeSystem.CoreLibrary);
                var method = new MethodReference(getter, module.TypeSystem.String, owner) { HasThis = true };
                return (string?)vm.Call(method, GenericContext.Empty, guest, [], virtualCall: true);
            }

            internal Exception AsException()
            {
                // These are the three VB error-number mappings inherited by derived exceptions.
                // All the other mappings require an exact framework type.
                foreach (var (type, _) in vm.Ancestors(guest.Type, frameworkMetadata: true))
                {
                    if (!PackageAssemblies.IsFramework(PackageAssemblies.Scope(type))) continue;
                    switch (type.FullName)
                    {
                        case "System.MissingMemberException": return new MissingMember(this);
                        case "System.AccessViolationException": return new AccessViolation(this);
                        case "System.Runtime.InteropServices.InvalidOleVariantTypeException": return new InvalidVariant(this);
                    }
                }
                return new Other(this);
            }

            private sealed class Other(VisualBasicGuestError error) : Exception
            {
                public override string Message => error.Read("get_Message")!;
                public override string? Source => error.Read("get_Source");
                public override string? HelpLink => error.Read("get_HelpLink");
            }
            private sealed class MissingMember(VisualBasicGuestError error) : MissingMemberException
            {
                public override string Message => error.Read("get_Message")!;
                public override string? Source => error.Read("get_Source");
                public override string? HelpLink => error.Read("get_HelpLink");
            }
            private sealed class AccessViolation(VisualBasicGuestError error) : AccessViolationException
            {
                public override string Message => error.Read("get_Message")!;
                public override string? Source => error.Read("get_Source");
                public override string? HelpLink => error.Read("get_HelpLink");
            }
            private sealed class InvalidVariant(VisualBasicGuestError error) : InvalidOleVariantTypeException
            {
                public override string Message => error.Read("get_Message")!;
                public override string? Source => error.Read("get_Source");
                public override string? HelpLink => error.Read("get_HelpLink");
            }
        }

        private static bool TryVisualBasicError(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = method.DeclaringType;
            var scope = PackageAssemblies.Scope(owner);
            if (scope.Name is not ("Microsoft.VisualBasic" or "Microsoft.VisualBasic.Core") || !PackageAssemblies.IsFramework(scope) ||
                owner is TypeSpecification || method is MethodSpecification || method.HasGenericParameters ||
                method.CallingConvention != MethodCallingConvention.Default || method.ExplicitThis) return false;

            if (method.HasThis)
            {
                return owner.FullName == "Microsoft.VisualBasic.ErrObject" && target is VisualBasicError state &&
                    TryVisualBasicErrorMember(vm, state, method, args, out result);
            }
            if (owner.FullName == "Microsoft.VisualBasic.Information" && method.Name == "Err" && method.Parameters.Count == 0 &&
                method.ReturnType.FullName == "Microsoft.VisualBasic.ErrObject" && PackageAssemblies.Scope(method.ReturnType).FullName == scope.FullName)
            {
                result = vm.ProjectError ??= new VisualBasicError(method.ReturnType);
                return true;
            }
            if (owner.FullName == "Microsoft.VisualBasic.Conversion" && method.Name == "ErrorToString" &&
                CapabilityType(method.ReturnType, "System.String"))
            {
                switch (method.Parameters)
                {
                    case []: result = vm.ProjectError == null ? "" : vm.ProjectError.Value.Description; return true;
                    case [{ ParameterType.MetadataType: MetadataType.Int32 }]:
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_VB
                        result = RuntimeErrObject.ErrorToString((int)args[0]!);
#else
                        result = Conversion.ErrorToString((int)args[0]!);
#endif
                        return true;
                    default: return false;
                }
            }
            if (owner.FullName != "Microsoft.VisualBasic.CompilerServices.ProjectData") return false;
            VisualBasicError ProjectError() => vm.ProjectError ??= new(new TypeReference("Microsoft.VisualBasic", "ErrObject", owner.Module, owner.Scope));
            if (method.Name == "CreateProjectError" && CapabilityType(method.ReturnType, "System.Exception") &&
                method.Parameters is [{ ParameterType.MetadataType: MetadataType.Int32 }])
            {
                result = ProjectError().Create((int)args[0]!);
                return true;
            }
            if (method.ReturnType.MetadataType != MetadataType.Void) return false;
            if (method.Name == "ClearProjectError" && method.Parameters.Count == 0)
            {
                vm.ProjectError?.Clear();
                return true;
            }
            if (method.Name != "SetProjectError" || method.Parameters.Count is < 1 or > 2 ||
                !CapabilityType(method.Parameters[0].ParameterType, "System.Exception") ||
                method.Parameters.Count == 2 && method.Parameters[1].ParameterType.MetadataType != MetadataType.Int32) return false;
            ProjectError().Capture(vm, args[0], args.Length == 2 ? (int)args[1]! : null);
            return true;
        }

        private static bool TryVisualBasicErrorMember(ManagedVm vm, VisualBasicError state, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var value = state.Value;
            switch (method.Name, method.ReturnType.MetadataType, method.Parameters)
            {
                case ("Clear", MetadataType.Void, []): state.Clear(); break;
                case ("GetException", _, []) when CapabilityType(method.ReturnType, "System.Exception"): result = state.Exception; break;
                case ("get_Erl", MetadataType.Int32, []): result = value.Erl; break;
                case ("get_Number", MetadataType.Int32, []): result = value.Number; break;
                case ("get_Description", MetadataType.String, []): result = value.Description; break;
                case ("get_Source", MetadataType.String, []):
                    if (state.Exception is Exception sourceError) vm.ExceptionSource(sourceError);
                    result = value.Source;
                    break;
                case ("get_HelpFile", MetadataType.String, []): result = value.HelpFile; break;
                case ("get_HelpContext", MetadataType.Int32, []): result = value.HelpContext; break;
                case ("set_Number", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Int32 }]): value.Number = (int)args[0]!; break;
                case ("set_Description", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.String }]): value.Description = (string)args[0]!; break;
                case ("set_Source", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.String }]): value.Source = (string)args[0]!; break;
                case ("set_HelpFile", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.String }]): value.HelpFile = (string)args[0]!; break;
                case ("set_HelpContext", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Int32 }]): value.HelpContext = (int)args[0]!; break;
                case ("Raise", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.Int32 }, { ParameterType.MetadataType: MetadataType.Object },
                    { ParameterType.MetadataType: MetadataType.Object }, { ParameterType.MetadataType: MetadataType.Object }, { ParameterType.MetadataType: MetadataType.Object }]):
                    value.Raise((int)args[0]!, args[1] ?? IlMachine.CurrentAssembly(vm, false).Name.Name, args[2], args[3], args[4]);
                    break;
                default: return false;
            }
            return true;
        }
    }
}
