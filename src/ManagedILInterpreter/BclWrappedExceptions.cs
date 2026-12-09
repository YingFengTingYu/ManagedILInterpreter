using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string RuntimeWrappedExceptionName = "System.Runtime.CompilerServices.RuntimeWrappedException";

        internal static bool IsErrorCategoryConstructor(MethodReference site) =>
            site.DeclaringType.FullName is "System.MissingMemberException" or "System.AccessViolationException" or "System.Runtime.InteropServices.InvalidOleVariantTypeException" &&
            CapabilityType(site.DeclaringType, site.DeclaringType.FullName, "System.Runtime.InteropServices") &&
            site.Name == ".ctor" && site.HasThis && !site.ExplicitThis && !site.HasGenericParameters && site is not MethodSpecification &&
            site.CallingConvention == MethodCallingConvention.Default && CapabilityType(site.ReturnType, "System.Void") &&
            site.Parameters.Count <= 2 && (site.Parameters.Count == 0 || CapabilityType(site.Parameters[0].ParameterType, "System.String")) &&
            (site.Parameters.Count < 2 || CapabilityType(site.Parameters[1].ParameterType, "System.Exception"));

        internal static bool WrapsNonExceptionThrows(AssemblyDefinition assembly)
        {
            var attribute = assembly.CustomAttributes.FirstOrDefault(a =>
                CapabilityType(a.AttributeType, "System.Runtime.CompilerServices.RuntimeCompatibilityAttribute"));
            return attribute?.Properties.Any(p => p.Name == "WrapNonExceptionThrows" &&
                p.Argument.Type.MetadataType == MetadataType.Boolean && p.Argument.Value is true) == true;
        }

        private static string? DisposedName(ManagedVm vm, MethodReference site, object? instance)
        {
            if (instance == null)
            {
                return null;
            }

            if (instance is BclType descriptor)
            {
                return site.Parameters[1].ParameterType.MetadataType == MetadataType.Object ? "System.RuntimeType" :
                                QualifiedTypeName(vm, descriptor.Metadata, includeAssembly: false);
            }

            if (site.Parameters[1].ParameterType.MetadataType != MetadataType.Object)
            {
                throw new InvalidCastException();
            }

            var type = RuntimeTypeOf(vm, site.Module, instance) ?? throw new VmFaultException("Cannot identify the disposed mod object.");
            return QualifiedTypeName(vm, type, includeAssembly: false);
        }

        // FileLoadException carries a filename supplied by the guest. These methods perform no file I/O.
        internal static bool IsFileLoadExceptionApi(MethodReference site) =>
            site.DeclaringType.FullName == "System.IO.FileLoadException" && site.HasThis && !site.HasGenericParameters &&
            (site.Name, site.ReturnType.MetadataType, site.Parameters) switch
            {
                (".ctor", MetadataType.Void, [] or [{ ParameterType.MetadataType: MetadataType.String }]) => true,
                (".ctor", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.String" or "System.Exception" }]) => true,
                (".ctor", MetadataType.Void, [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.Exception" }]) => true,
                ("get_FileName" or "get_Message", MetadataType.String, []) => true,
                _ => false
            };

        internal static bool IsFileNotFoundExceptionGetter(MethodReference site) =>
            CapabilityType(site.DeclaringType, "System.IO.FileNotFoundException", "System.IO") &&
            site.HasThis && ValidScalarSignature(site) && site.Parameters.Count == 0 &&
            site.ReturnType.MetadataType == MetadataType.String && site.Name is "get_FileName" or "get_Message";

        internal static bool IsFileNotFoundExceptionConstructor(MethodReference site) =>
            CapabilityType(site.DeclaringType, "System.IO.FileNotFoundException", "System.IO") && site.HasThis &&
            ValidScalarSignature(site) && site.FullName is
                "System.Void System.IO.FileNotFoundException::.ctor()" or
                "System.Void System.IO.FileNotFoundException::.ctor(System.String)" or
                "System.Void System.IO.FileNotFoundException::.ctor(System.String,System.String)" or
                "System.Void System.IO.FileNotFoundException::.ctor(System.String,System.Exception)" or
                "System.Void System.IO.FileNotFoundException::.ctor(System.String,System.String,System.Exception)";

        internal static bool IsEndOfStreamExceptionConstructor(MethodReference site) =>
            CapabilityType(site.DeclaringType, "System.IO.EndOfStreamException", "System.IO") && site.HasThis &&
            ValidScalarSignature(site) && site.FullName is
                "System.Void System.IO.EndOfStreamException::.ctor()" or
                "System.Void System.IO.EndOfStreamException::.ctor(System.String)" or
                "System.Void System.IO.EndOfStreamException::.ctor(System.String,System.Exception)";

        internal static bool IsUnreachableExceptionConstructor(MethodReference site) =>
            site.HasThis && site.Name == ".ctor" && ValidScalarSignature(site) &&
            CapabilityType(site.DeclaringType, "System.Diagnostics.UnreachableException") &&
            site.ReturnType.MetadataType == MetadataType.Void && site.Parameters is
                [] or [{ ParameterType.MetadataType: MetadataType.String }] or
                [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.Exception" }];

        private static Exception? AsException(object? value) => value switch
        {
            null => null,
            Exception exception => exception,
            GuestObject guest => new GuestException(guest),
            _ => throw new InvalidCastException()
        };

        private sealed record GuestDispatchInfo(TypeReference Type, object Source, GuestStackTrace? Trace) : IFrameworkValue;

        private static bool TryWrappedException(ManagedVm vm, MethodReference site, object? target, object?[] args, bool construct, out object? result)
        {
            if (TryTypeLoadFailure(vm, site, target, out result))
            {
                return true;
            }
            if (site.DeclaringType.FullName is "System.AggregateException" or "System.Exception" &&
                TryAggregate(vm, site, target, args, construct, out result))
            {
                return true;
            }

            result = null;
            if (IsErrorCategoryConstructor(site) && (construct ||
                target is GuestObject derived && vm.IsGuestAssignable(derived.Type, site.DeclaringType)))
            {
                string? message = args.Length > 0 ? (string?)args[0] : null;
                var inner = args.Length == 2 ? AsException(args[1]) : null;
                Exception error = site.DeclaringType.FullName switch
                {
                    "System.MissingMemberException" => args.Length == 0 ? new MissingMemberException() : new MissingMemberException(message, inner),
                    "System.AccessViolationException" => args.Length == 0 ? new AccessViolationException() : new AccessViolationException(message, inner),
                    _ => args.Length == 0 ? new System.Runtime.InteropServices.InvalidOleVariantTypeException() :
                        new System.Runtime.InteropServices.InvalidOleVariantTypeException(message, inner)
                };
                if (construct) result = error;
                else
                {
                    var guest = (GuestObject)target!;
                    guest.ExceptionState = new(args.Length == 0 ? error.Message : message, args.Length == 2 ? args[1] : null);
                    guest.ExceptionHResult = error.HResult;
                }
                return true;
            }
            if (CapabilityType(site.DeclaringType, RuntimeWrappedExceptionName) && site.HasThis && ValidScalarSignature(site))
            {
                if (construct && site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void &&
                    site.Parameters is [{ ParameterType.MetadataType: MetadataType.Object }])
                {
                    result = PortableExceptionKinds.Wrap(args[0], site.Module);
                    return true;
                }
                if (PortableExceptionKinds.TryWrappedPayload(target, out var payload) && site.Name == "get_WrappedException" &&
                    site.Parameters.Count == 0 && site.ReturnType.MetadataType == MetadataType.Object)
                {
                    result = payload;
                    return true;
                }
            }
            if (target is ArgumentException argument && site.FullName == "System.String System.ArgumentException::get_ParamName()" && site.HasThis)
            {
                result = argument.ParamName;
                return true;
            }
            if (target is TypeInitializationException initialization && site.FullName == "System.String System.TypeInitializationException::get_TypeName()" && site.HasThis)
            {
                result = initialization.TypeName;
                return true;
            }
            if (target is TypeLoadException missingType && site.Name == "get_TypeName" && site.HasThis &&
                ValidScalarSignature(site) && CapabilityType(site.DeclaringType, "System.TypeLoadException") &&
                site.Parameters.Count == 0 && CapabilityType(site.ReturnType, "System.String"))
            {
                result = vm.MissingTypeNames.TryGetValue(missingType, out var name) ? name : missingType.TypeName;
                return true;
            }
            if (site.DeclaringType.FullName == "System.Runtime.ExceptionServices.ExceptionDispatchInfo")
            {
                switch (site.FullName, target)
                {
                    case ("System.Runtime.ExceptionServices.ExceptionDispatchInfo System.Runtime.ExceptionServices.ExceptionDispatchInfo::Capture(System.Exception)", null):
                        PortableHostGuards.ThrowIfNull(args[0], "source");
                        result = new GuestDispatchInfo(site.DeclaringType, args[0]!, vm.ExceptionTrace(args[0]!));
                        return true;
                    case ("System.Exception System.Runtime.ExceptionServices.ExceptionDispatchInfo::get_SourceException()", GuestDispatchInfo captured):
                        result = captured.Source;
                        return true;
                    case ("System.Void System.Runtime.ExceptionServices.ExceptionDispatchInfo::Throw()", GuestDispatchInfo captured):
                        throw new RestoredGuestException(AsException(captured.Source)!, captured.Trace);
                    case ("System.Void System.Runtime.ExceptionServices.ExceptionDispatchInfo::Throw(System.Exception)", null):
                        throw new RestoredGuestException(AsException(args[0]) ?? throw new ArgumentNullException("source"), vm.ExceptionTrace(args[0]!));
                    case ("System.Exception System.Runtime.ExceptionServices.ExceptionDispatchInfo::SetCurrentStackTrace(System.Exception)", null):
                        PortableHostGuards.ThrowIfNull(args[0], "source");
                        vm.SetRemoteTrace(args[0]!, vm.TraceText(new GuestStackTrace(IlMachine.CaptureFrames(vm))));
                        result = args[0];
                        return true;
                    case ("System.Exception System.Runtime.ExceptionServices.ExceptionDispatchInfo::SetRemoteStackTrace(System.Exception,System.String)", null):
                        PortableHostGuards.ThrowIfNull(args[0], "source");
                        PortableHostGuards.ThrowIfNull(args[1], "stackTrace");
                        vm.SetRemoteTrace(args[0]!, (string)args[1]!);
                        result = args[0];
                        return true;
                }
                return false;
            }

            if (target is FileLoadException file && IsFileLoadExceptionApi(site) && site.Name is "get_FileName" or "get_Message")
            {
                result = site.Name == "get_FileName" ? file.FileName : file.Message;
                return true;
            }
            if (target is FileNotFoundException missing && IsFileNotFoundExceptionGetter(site))
            {
                result = site.Name == "get_FileName" ? missing.FileName : missing.Message;
                return true;
            }
            if (!construct || site.Name != ".ctor")
            {
                return false;
            }
            if (IsUnreachableExceptionConstructor(site))
            {
                result = args.Length switch
                {
                    0 => PortableExceptionKinds.Unreachable(site.Module),
                    1 => PortableExceptionKinds.Unreachable(site.Module, (string?)args[0]),
                    _ => PortableExceptionKinds.Unreachable(site.Module, (string?)args[0], AsException(args[1]))
                };
                return true;
            }

            if (site.FullName == "System.Void System.TypeInitializationException::.ctor(System.String,System.Exception)" && site.HasThis)
            {
                result = new TypeInitializationException((string?)args[0], AsException(args[1]));
            }
            else if (site.DeclaringType.FullName == "System.Reflection.TargetInvocationException")
            {
                result = site.Parameters switch
                {
                    [{ ParameterType.FullName: "System.Exception" }] => new TargetInvocationException(AsException(args[0])),
                    [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.Exception" }] =>
                        new TargetInvocationException((string?)args[0], AsException(args[1])),
                    _ => null
                };
            }
            else if (IsFileLoadExceptionApi(site))
            {
                result = site.Parameters.Count switch
                {
                    0 => new FileLoadException(),
                    1 => new FileLoadException((string?)args[0]),
                    2 when site.Parameters[1].ParameterType.MetadataType == MetadataType.String => new FileLoadException((string?)args[0], (string?)args[1]),
                    2 => new FileLoadException((string?)args[0], AsException(args[1])),
                    _ => new FileLoadException((string?)args[0], (string?)args[1], AsException(args[2]))
                };
            }
            else if (IsFileNotFoundExceptionConstructor(site))
            {
                result = site.Parameters.Count switch
                {
                    0 => new FileNotFoundException(),
                    1 => new FileNotFoundException((string?)args[0]),
                    2 when site.Parameters[1].ParameterType.MetadataType == MetadataType.String => new FileNotFoundException((string?)args[0], (string?)args[1]),
                    2 => new FileNotFoundException((string?)args[0], AsException(args[1])),
                    _ => new FileNotFoundException((string?)args[0], (string?)args[1], AsException(args[2]))
                };
            }
            else if (IsEndOfStreamExceptionConstructor(site))
            {
                result = site.Parameters.Count switch
                {
                    0 => new EndOfStreamException(),
                    1 => new EndOfStreamException((string?)args[0]),
                    _ => new EndOfStreamException((string?)args[0], AsException(args[1]))
                };
            }
            else if (CapabilityType(site.DeclaringType, "System.TypeLoadException") && site.HasThis &&
                ValidScalarSignature(site) && site.ReturnType.MetadataType == MetadataType.Void)
            {
                result = site.Parameters switch
                {
                    [] => new TypeLoadException(),
                    [{ ParameterType.MetadataType: MetadataType.String }] => new TypeLoadException((string?)args[0]),
                    [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.Exception" }] =>
                        new TypeLoadException((string?)args[0], AsException(args[1])),
                    _ => null
                };
            }
            else if (site.DeclaringType.FullName == "System.ApplicationException")
            {
                result = site.Parameters switch
                {
                    [] => new ApplicationException(),
                    [{ ParameterType.MetadataType: MetadataType.String }] => new ApplicationException((string?)args[0]),
                    [{ ParameterType.MetadataType: MetadataType.String }, { ParameterType.FullName: "System.Exception" }] => new ApplicationException((string?)args[0], AsException(args[1])),
                    _ => null
                };
            }
            return result != null;
        }
    }
}
