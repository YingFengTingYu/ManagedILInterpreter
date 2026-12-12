#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Half = ManagedILInterpreter.PortableHalf;
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{

    // The interpreter routes only recognized assembly identities here. These bindings
    // call specific managed APIs statically so trimming cannot change the mod surface.
    internal static partial class ManagedBcl
    {
        private interface IFrameworkValue
        {
            TypeReference Type { get; }
        }

        internal static bool IsModeledValueType(object? value) => value is IFrameworkValue { Type.IsValueType: true };

        private static string OpenName(TypeReference type) => type is GenericInstanceType generic
            ? generic.ElementType.FullName : type.FullName;

        private static bool Matches(TypeReference actual, TypeReference expected)
        {
            if (ReferenceEquals(actual, expected)) return true;
            // Compare closed types component by component. TypeKey includes
            // assembly and load-context identity for each named component.
            if (actual is GenericInstanceType a && expected is GenericInstanceType b)
            {
                if (a.GenericArguments.Count != b.GenericArguments.Count || !Matches(a.ElementType, b.ElementType))
                    return false;
                for (int i = 0; i < a.GenericArguments.Count; i++)
                    if (!Matches(a.GenericArguments[i], b.GenericArguments[i])) return false;
                return true;
            }
            return ManagedVm.TypeKey(actual) == ManagedVm.TypeKey(expected);
        }

        // The guest has no attached managed debugger. Debugger.Log discards its message in that state.
        internal static bool IsDebuggerLog(MethodReference method) =>
            method.DeclaringType.FullName == "System.Diagnostics.Debugger" && method.Name == "Log" && !method.HasThis &&
            !method.HasGenericParameters && method.ReturnType.MetadataType == MetadataType.Void && method.Parameters is
            [{ ParameterType.MetadataType: MetadataType.Int32 }, { ParameterType.MetadataType: MetadataType.String },
            { ParameterType.MetadataType: MetadataType.String }];

        internal static bool IsProcessBitness(MethodReference method) => !method.HasThis &&
            method.DeclaringType.FullName == "System.Environment" && method.Name == "get_Is64BitProcess" &&
            method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Boolean;

        public static bool TryInvoke(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, bool construct, out object? result)
        {
            try
            {
                if (vm.Profile.ValidateOnDemand && PackageAssemblies.IsFramework(PackageAssemblies.Scope(method.DeclaringType)) &&
                    vm.UnavailableCapability(method.DeclaringType, method))
                    throw new VmFaultException($"Unavailable framework call '{method.FullName}'.");
                // Pinning and reading length do not observe the character contents.
                if (target is string && !(method.DeclaringType.MetadataType == MetadataType.String &&
                    method.Name is "GetPinnableReference" or "get_Length"))
                {
                    target = vm.PublishString(target);
                }
                bool identityOnly = method.Name == "ReferenceEquals" && method.DeclaringType.MetadataType == MetadataType.Object || IsRuntimeIdentityHash(method);
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] is string text)
                    {
                        args[i] = identityOnly ? vm.PublishedString(text) : vm.PublishString(text);
                    }
                }
                bool handled = TryInvokeCore(vm, method, generics, target, args, construct, out result);
                if (result is BclType type)
                {
                    result = InternType(vm, type);
                }

                return handled;
            }
            catch (InvalidOperationException error) when (error.GetBaseException() is VmLimitException or VmFaultException)
            {
                // A framework sort may wrap a comparer failure, including when another collection enumerates it.
                // Keep interpreter faults outside guest exception handlers.
                PortableHostGuards.Rethrow(error.GetBaseException());
                throw;
            }
        }

        private static bool TryInvokeCore(ManagedVm vm, MethodReference method, GenericContext generics,
            object? target, object?[] args, bool construct, out object? result)
        {
            var owner = OpenName(method.DeclaringType);
            var name = method.Name;
            result = null;
            if (!construct && method.DeclaringType.Namespace == "System.Xml.Linq")
                return TryReadXml(vm, method, target, args, out result);
            // A modeled List<T> has already been selected by the binding profile.
            // Avoid probing unrelated BCL families for each loop iteration.
            if (target is BclList && owner == ListName && method.HasThis && !construct &&
                name is ("get_Count" or "get_Item" or "set_Item" or "Add"))
                return TryCollections(vm, method, generics, target, args, false, out result);
            if (!construct && name == "DivRem" && TryMathDivRem(vm, method, args, out result)) return true;
            if (!method.HasThis && !construct && (owner is ("System.Math" or "System.MathF") ||
                owner == "System.BitConverter" && name is ("DoubleToUInt64Bits" or "DoubleToInt64Bits" or
                    "SingleToUInt32Bits" or "SingleToInt32Bits")))
            {
                if (TryGeneratedScalar(vm, method, target, args, construct, out result)) return true;
            }
            if (method.HasThis && !construct && name == "CompareTo" && owner is ("System.Int128" or "System.UInt128") &&
                TryWideNumericCall(vm, method, target is VmReference wide ? wide.Value : target, args, out result))
                return true;
            if (target is BclDelegate callback && name == "Invoke" && method.HasThis && !construct &&
                owner == OpenName(callback.Type))
            {
                return TryDelegate(vm, method, generics, target, args, construct, out result);
            }
            if (owner == "System.Object" && name == ".ctor" && method.HasThis && args.Length == 0 &&
                !construct && target is GuestObject && method.ReturnType.MetadataType == MetadataType.Void)
            {
                return true;
            }
            if (IsRuntimeIdentityHash(method))
            {
                result = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(args[0]);
                return true;
            }
            if (target is BclType reflectedType && TrySignatureReflection(vm, method, reflectedType, args, out result)) return true;
            if (TryArrayPool(vm, method, target, args, construct, out result)) return true;
            if (owner == LazyName && TryLazy(vm, method, target, args, construct, out result)) return true;
            if ((owner is StrongBoxName or StrongBoxInterface) && TryStrongBox(vm, method, target, args, construct, out result)) return true;
            if ((owner == BigIntegerName || target is System.Numerics.BigInteger) &&
                (TryBigIntegerData(vm, method, target, args, construct, out result) ||
                 TryBigIntegerArithmetic(vm, method, target, args, construct, out result)))
            {
                return true;
            }
            if (TryMemoryView(vm, method, target, args, construct, out result) || TryArraySegment(vm, method, target, args, construct, out result))
            {
                return true;
            }
            if (owner == ReflectionBinderName && !construct && IsGuestBinderBaseConstructor(vm, method, target)) return true;
            if ((owner is ReflectionBinderName or "System.DefaultBinder" || owner == "System.Type" && name == "get_DefaultBinder") &&
                TryDefaultBinder(vm, method, target, args, out result)) return true;
            if (TryEmptyFileHandle(method, target, args, construct, out result))
            {
                return true;
            }
            if (owner is JsonOptionsName or JsonSerializerName or JsonExceptionName &&
                TryGuestJson(vm, method, generics, target, args, construct, out result))
            {
                return true;
            }
            if (owner == ResourceManagerType && TryResourceManager(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (name == "CompareTo" && target is string left && method.HasThis &&
                method.ReturnType.MetadataType == MetadataType.Int32 && method.Parameters is [{ ParameterType: var compared }] &&
                (owner == "System.String" && compared.MetadataType is MetadataType.String or MetadataType.Object ||
                    owner == "System.IComparable" && compared.MetadataType == MetadataType.Object && ValidScalarSignature(method) ||
                    compared.MetadataType == MetadataType.String && !method.HasGenericParameters && !method.ExplicitThis &&
                    method.CallingConvention == MethodCallingConvention.Default &&
                    IsFrameworkGeneric(method.DeclaringType, "System.IComparable`1", compared)))
            {
                if (args[0] is not (null or string))
                {
                    throw new ArgumentException("Object must be of type String.", "value");
                }

                result = vm.Profile.CurrentCulture.CompareInfo.Compare(left, (string?)args[0]);
                return true;
            }
            if (TryReferenceKeys(vm, method, target, args, out result))
            {
                return true;
            }

            if (owner == "System.Uri" && TryUri(method, target, args, construct, out result))
            {
                return true;
            }

            if (owner is "System.Net.IPAddress" or "System.Net.IPEndPoint" or "System.Net.EndPoint" && IsEndpointValueApi(method))
            {
                return TryEndpointValue(method, target, args, construct, out result);
            }
            if (vm.LoopbackTcp != null && TryTcpListener(vm, method, target, args, construct, out result) ||
                TryTcpStream(vm, method, target, args, out result))
            {
                return true;
            }
            if (owner is SocketExceptionName or Win32ExceptionName or ExternalExceptionName &&
                TrySocketException(method, target, args, construct, out result)) return true;

            if (owner == "System.Runtime.CompilerServices.ConditionalWeakTable`2")
            {
                return TryWeakTable(vm, method, target, args, construct, out result);
            }

            if (owner is InterpolationHandlerName or BuilderHandlerName)
            {
                return TryInterpolation(vm, method, target, args, construct, out result);
            }
            if (owner == "System.Text.StringBuilder" && target is MutableText builder && method.HasThis && ValidScalarSignature(method) &&
                method.Name is "Append" or "AppendLine" && method.ReturnType.FullName == owner &&
                args.Length is 1 or 2 && (args.Length == 1 || method.Parameters[0].ParameterType.FullName == "System.IFormatProvider") &&
                method.Parameters[^1].ParameterType is ByReferenceType { ElementType.FullName: BuilderHandlerName } &&
                args[^1] is VmReference { Value: Interpolation { Destination: not null } })
            {
                if (method.Name == "AppendLine")
                {
                    CheckLength(builder.Text.Length + System.Environment.NewLine.Length);
                    builder.Text.AppendLine();
                }
                result = builder; return true;
            }
            // Roslyn uses constrained. callvirt Object.ToString for this ref struct override.
            if (owner == "System.Object" && target is Interpolation interpolation &&
                method.HasThis && method.Name == "ToString" && args.Length == 0 && method.ReturnType.MetadataType == MetadataType.String)
            {
                result = InterpolatedText(vm, interpolation);
                return true;
            }
            if (owner == "System.String" && method.Name == "Create" && !method.HasThis &&
                args.Length is 2 or 3 && method.Parameters[^1].ParameterType is ByReferenceType handlerType &&
                handlerType.ElementType.FullName == InterpolationHandlerName && args[^1] is VmReference { Value: Interpolation formatted } byRef)
            {
                result = InterpolatedText(vm, formatted);
                byRef.Value = formatted with { Buffer = [], Initial = null, Length = 0 };
                return true;
            }
            if (TryNegativeGuard(method, args))
            {
                return true;
            }

            if (TryLegacyCollection(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (vm.Profile.MonoCompatibility && target is string source && TryMonoEmptyLastIndex(method, source, args, out result))
            {
                return true;
            }

            if (vm.Files is { } files && method.DeclaringType.Namespace == "System.IO" && IsPackageFileApi(method))
            {
                result = files.Invoke(vm, method, target, args);
                return true;
            }
            if (TryNativeInteger(method, target, args, out result))
            {
                return true;
            }
            if (TryArgumentIterator(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (TryGuestEncoding(vm, method, target, args, construct, out result) ||
                TryEncodingCodePage(vm, method, args, out result) ||
                TryInlineIntrinsic(vm, method, args, out result) || TryBinarySpan(vm, method, args, out result) ||
                TrySpan(vm, method, target, args, construct, out result) || TryTextSpan(vm, method, target, args, out result))
            {
                return true;
            }
            if (owner == FormatterType && vm.Profile.MonoCompatibility && IsNrbfMethod(method))
            {
                return TryNrbf(vm, method, target, args, construct, out result);
            }

            if (IsConsoleApi(vm.Profile, method))
            {
                return vm.ConsoleStreams.Invoke(vm, method, args, out result);
            }

            if (IsDebuggerLog(method))
            {
                return true;
            }

            if (TryEnvironment(vm, method, target, args, out result))
            {
                return true;
            }

            if (construct && IsAttributeBuilderConstructor(method))
            {
                result = BuildAttributeData(vm, method, args);
                return true;
            }
            if ((owner == DynamicMethodType || target is BclMethod) && TryEmitDynamicMethod(vm, method, target, args, construct, out result))
                return true;
            if (owner == "System.Reflection.Emit.AssemblyBuilder" && TryEmitAssemblyReflection(vm, method, target, args, out result))
                return true;
            if (target is EmitLocal && owner == EmitLocalInfoName && TryEmitIL(vm, method, target, args, out result))
                return true;
            if (IsEmitCall(vm, method) || IsSupportedEmitMemberGetter(method))
            {
                if (TryEmitTypes(vm, method, target, args, out result) ||
                    TryEmitMembers(vm, method, target, args, out result) ||
                    TryEmitIL(vm, method, target, args, out result)) return true;
                RejectEmitCall(vm, method, args, construct);
            }

            if (TryWaitEvent(method, target, args, construct, out result) || TryRuntimeCapability(vm, method, target, args, construct, out result) ||
                TrySingleThreadApi(vm, method, target, args, out result))
            {
                return true;
            }
            if (TryChannel(vm, method, target, args, construct, out result) ||
                TryChannelEnumeration(vm, method, target, args, out result) ||
                TryTask(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (TryCancellation(vm, method, target, args, construct, out result) ||
                TrySemaphore(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (TryTuple(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (TryExceptionData(vm, method, target, args, out result) || TryWrappedException(vm, method, target, args, construct, out result))
            {
                return true;
            }

            if (!method.HasThis && owner == "System.ArgumentException" && ValidScalarSignature(method) && method.FullName is
                            "System.Void System.ArgumentException::ThrowIfNullOrWhiteSpace(System.String,System.String)" or
                            "System.Void System.ArgumentException::ThrowIfNullOrEmpty(System.String,System.String)")
            {
                if (method.Name == "ThrowIfNullOrEmpty")
                {
                    PortableHostGuards.ThrowIfNullOrEmpty((string?)args[0], (string?)args[1]);
                }
                else
                {
                    PortableHostGuards.ThrowIfNullOrWhiteSpace((string?)args[0], (string?)args[1]);
                }

                return true;
            }
            if (owner == ArgumentRangeExceptionName && TryArgumentRangeGuard(vm, method, target, args, out result))
            {
                return true;
            }

            if (owner == "System.ArgumentNullException" && name == "ThrowIfNull" && !method.HasThis && method.ReturnType.MetadataType == MetadataType.Void &&
                method.Parameters is [{ ParameterType.MetadataType: MetadataType.Object }, { ParameterType.MetadataType: MetadataType.String }])
            {
                PortableHostGuards.ThrowIfNull(args[0], (string?)args[1]);
                return true;
            }
            if (TryFormatterConverter(method, target, args, construct, out result))
            {
                return true;
            }

            if (owner == "System.ObjectDisposedException" && ValidScalarSignature(method))
            {
                if (!method.HasThis && method.FullName is
                    "System.Void System.ObjectDisposedException::ThrowIf(System.Boolean,System.Object)" or
                    "System.Void System.ObjectDisposedException::ThrowIf(System.Boolean,System.Type)")
                {
                    if (args[0] is true)
                    {
                        throw new ObjectDisposedException(DisposedName(vm, method, args[1]));
                    }

                    return true;
                }
                if (!method.HasThis)
                {
                    return false;
                }

                switch (method.FullName)
                {
                    case "System.Void System.ObjectDisposedException::.ctor(System.String)" when construct:
                        result = new ObjectDisposedException((string?)args[0]); return true;
                    case "System.Void System.ObjectDisposedException::.ctor(System.String,System.String)" when construct:
                        result = new ObjectDisposedException((string?)args[0], (string?)args[1]); return true;
                    case "System.Void System.ObjectDisposedException::.ctor(System.String,System.Exception)" when construct:
                        result = new ObjectDisposedException((string?)args[0], AsException(args[1])); return true;
                    case "System.String System.ObjectDisposedException::get_ObjectName()" when target is ObjectDisposedException disposed:
                        result = disposed.ObjectName; return true;
                }
            }
            if (target is GuestObject guestError && (owner == "System.Exception" ||
                method.FullName == "System.Void System.SystemException::.ctor(System.String,System.Exception)"))
            {
                switch (name, args)
                {
                    case (".ctor", [] or [string or null] or [string or null, _]):
                        guestError.ExceptionState = new(args.Length > 0 ? args[0] as string : null, args.Length == 2 ? args[1] : null);
                        guestError.ExceptionHResult = owner == "System.SystemException" ? unchecked((int)0x80131501) : unchecked((int)0x80131500);
                        return true;
                    case ("get_HResult", []) when method.FullName == "System.Int32 System.Exception::get_HResult()":
                        result = guestError.ExceptionHResult; return true;
                    case ("set_HResult", [int code]) when method.FullName == "System.Void System.Exception::set_HResult(System.Int32)":
                        guestError.ExceptionHResult = code; return true;
                    case ("get_Message", []):
                        result = guestError.BaseExceptionMessage;
                        return true;
                    case ("get_InnerException", []): result = guestError.ExceptionState?.Inner; return true;
                    case ("get_Source", []) when method.FullName == "System.String System.Exception::get_Source()":
                        var state = guestError.ExceptionState ?? new(null, null);
                        result = state.Source;
                        if (result == null && vm.ExceptionTrace(guestError)?.Frames.FirstOrDefault()?.Method is { } origin)
                        {
                            result = origin.Module.Assembly.Name.Name;
                            guestError.ExceptionState = state with { Source = (string)result };
                        }
                        return true;
                    case ("set_Source", [string or null]) when method.FullName == "System.Void System.Exception::set_Source(System.String)":
                        guestError.ExceptionState = (guestError.ExceptionState ?? new(null, null)) with { Source = (string?)args[0] };
                        return true;
                    case ("get_HelpLink", []) when method.FullName == "System.String System.Exception::get_HelpLink()":
                        result = guestError.ExceptionState?.HelpLink;
                        return true;
                    case ("set_HelpLink", [string or null]) when method.FullName == "System.Void System.Exception::set_HelpLink(System.String)":
                        guestError.ExceptionState = (guestError.ExceptionState ?? new(null, null)) with { HelpLink = (string?)args[0] };
                        return true;
                }
            }
            if (construct && owner == "System.Exception" && name == ".ctor" && args is [string or null, var inner])
            {
                result = new Exception((string?)args[0], inner switch { null => null, Exception e => e, _ => new GuestException(inner) });
                return true;
            }
            if (TryStackApi(vm, method, target, args, out result))
            {
                return true;
            }

            if (TryExpression(vm, method, target, args, out result))
            {
                return true;
            }

            if (TryDynamicBinder(vm, method, target, args, out result) || TryCallSite(vm, method, target, args, out result)) return true;

            if (IsInterlocked(method)) { result = InterlockedCall(vm, method, args); return true; }
            if (IsProcessBitness(method)) { result = Environment.Is64BitProcess; return true; }
            if (IsMarshalLayout(method)) { result = MarshalLayout(vm, method, args); return true; }
            if (IsMarshalStructure(method)) { result = MarshalStructure(vm, method, args); return true; }
            if (TryDelegate(vm, method, generics, target, args, construct, out result))
            {
                return true;
            }

            if (owner is "System.Index" or "System.Range")
            {
                return TryRangeValue(vm, method, target, args, construct, out result);
            }
            if (owner == ParameterModifierName)
            {
                return TryParameterModifier(vm, method, target, args, construct, out result);
            }

            if (TryMemory(vm, method, target, args, construct, out result) || TryPair(vm, method, target, args, construct, out result) ||
                TryDictionaryEntry(vm, method, target, args, construct, out result) ||
                TryFormatting(vm, method, target, args, construct, out result) ||
                TryGeneratedScalar(vm, method, target is VmReference reference && name != ".ctor" ? reference.Value : target,
                args, construct, out result))
            {
                return true;
            }
            if (target is VmReference address)
            {
                target = address.Value;
            }
            if (target is BclPair pair && name == "ToString" && method.HasThis && args.Length == 0 &&
                method.ReturnType.MetadataType == MetadataType.String && owner is PairName or "System.ValueType" or "System.Object")
            {
                var system = method.Module.TypeSystem;
                var stringify = new MethodReference("ToString", system.String, system.Object) { HasThis = true };
                string? Text(object? item) => item is null ? "" : (string?)vm.Call(stringify, GenericContext.Empty, item, [], true);
                result = "[" + Text(pair.Key) + ", " + Text(pair.Value) + "]";
                return true;
            }

            if (TryComparer(vm, method, target, args, out result)
                        || TryEnum(vm, method, target, args, out result)
                        || TryReadOnlyCollectionFactory(vm, method, args, out result)
                        || TryLinq(vm, method, target, args, out result)
                        || TryCollections(vm, method, generics, target, args, construct, out result)
                        || TryLanguage(vm, method, generics, target, args, out result)
                        || TryReflection(vm, method, generics, target, args, out result))
            {
                return true;
            }

            switch (owner)
            {
                case "System.Nullable":
                    return TryStaticNullable(vm, method, args, out result);
                case "System.EventArgs" when !construct && target is GuestObject eventArgs && method.HasThis &&
                    ValidScalarSignature(method) && method.FullName == "System.Void System.EventArgs::.ctor()" &&
                    vm.IsGuestAssignable(eventArgs.Type, method.DeclaringType):
                    return true;
                case "System.IConvertible" when target is IConvertible convertible && method.HasThis && ValidScalarSignature(method) &&
                    method.FullName == "System.Char System.IConvertible::ToChar(System.IFormatProvider)":
                    result = convertible.ToChar(NumberFormatProvider(vm, method.Module, args[0])); return true;
                case "System.Object":
                case "System.ValueType":
                    switch (name, args.Length)
                    {
                        case ("MemberwiseClone", 0): result = vm.ShallowClone(target!); return true;
                        case ("Finalize", 0) when owner == "System.Object" && method.HasThis: return true;
                        case (".ctor", 0): result = construct ? new object() : null; return true;
                        case ("ReferenceEquals", 2): result = ReferenceEquals(args[0], args[1]); return true;
                        case ("Equals", 2): result = ReferenceEquals(args[0], args[1]) || ObjectKeyEquals(vm, args[0], args[1]); return true;
                        case ("Equals", 1): result = FallbackEquals(vm, target, args[0]); return true;
                        case ("GetHashCode", 0): result = FallbackHash(vm, target!); return true;
                        case ("ToString", 0): result = FormatValue(vm, target); return true;
                    }
                    break;
                case "System.String":
                    if (method.HasThis && target is string pinned && name == "GetPinnableReference" && args.Length == 0 &&
                        vm.ResolveType(method.ReturnType, generics) is ByReferenceType { ElementType.MetadataType: MetadataType.Char })
                    {
                        result = vm.MemoryAddress(vm.StringData(pinned), method.Module.TypeSystem.Char);
                        return true;
                    }
                    return TryCreateString(vm, method, args, out result) ||
                        TryString(vm, method, target as string, args, out result);
                case "System.Text.Rune" when !method.HasThis && args is [Rune scalar] && ValidScalarSignature(method) &&
                    method.FullName is "System.Text.Rune System.Text.Rune::ToUpperOrdinal(System.Text.Rune)" or
                        "System.Text.Rune System.Text.Rune::ToLowerOrdinal(System.Text.Rune)":
                    result = OrdinalCase(scalar, name == "ToUpperOrdinal"); return true;
                case "System.Text.Rune" when method.HasThis && target is Rune rune && ValidScalarSignature(method) &&
                    method.FullName == "System.Boolean System.Text.Rune::Equals(System.Object)":
                    result = rune.Equals(args[0]); return true;
                case "System.Convert" when !method.HasThis && ValidScalarSignature(method) &&
                    method.FullName == "System.String System.Convert::ToString(System.Object,System.IFormatProvider)":
                    result = ConvertText(vm, method, args); return true;
                case "System.Convert" when name is "ToHexString" or "ToHexStringLower" or "FromHexString":
                    return TryHexString(vm, method, args, out result);
                case "System.Convert" when args.Length == 1:
                    if (!method.HasThis && ValidScalarSignature(method))
                    {
                        if (method.FullName == "System.String System.Convert::ToBase64String(System.Byte[])")
                        {
                            var bytes = (byte[]?)args[0] ?? throw new ArgumentNullException("inArray");
                            if (((long)bytes.Length + 2) / 3 * 4 > MaxCollectionLength)
                            {
                                throw new VmLimitException("Base64 text exceeds the mod size limit.");
                            }

                            vm.ChargeBlock(bytes.Length);
                            result = Convert.ToBase64String(bytes); return true;
                        }
                        if (method.FullName == "System.Byte[] System.Convert::FromBase64String(System.String)")
                        {
                            var text = (string?)args[0] ?? throw new ArgumentNullException("s");
                            vm.ChargeBlock(text.Length);
                            result = vm.TrackScalarArray((ArrayType)method.ReturnType, Convert.FromBase64String(text)); return true;
                        }
                    }
                    if (args[0] is null or IConvertible)
                    {
                        return ConvertPrimitive(vm, name, args[0], out result);
                    }

                    break;
                case "System.IDisposable" when name == "Dispose" && target is BclIterator iterator:
                    iterator.Dispose(); return true;
                case "System.Array":
                    if (!method.HasThis && method.FullName == "System.Int32 System.Array::get_MaxLength()")
                    {
                        result = PortableHostUtilities.ArrayMaxLength;
                        return true;
                    }
                    return TryArrayShape(vm, method, target, args, out result) ||
                        TryArrayBinarySearch(vm, method, args, out result) ||
                        TryArrayReverse(vm, method, args) || TryArraySort(vm, method, args) ||
                        TryArray(vm, method, generics, target as Array, args, out result);
                case "System.IEquatable`1" when target is Index or System.Range:
                    return TryRangeEquality(method, target, args, out result);
                case "System.Runtime.CompilerServices.RuntimeHelpers":
                    if (TryGetSubArray(vm, method, args, out result))
                    {
                        return true;
                    }
                    if (!method.HasThis && name == "get_OffsetToStringData" && args.Length == 0 &&
                        method.ReturnType.MetadataType == MetadataType.Int32)
                    {
                        result = ManagedVm.StringDataOffset; return true;
                    }
                    if (name == "GetObjectValue" && args.Length == 1)
                    {
                        result = vm.Copy(args[0]); return true;
                    }
                    if (name == "InitializeArray" && args is [var destination, var handle] &&
                        (destination is GuestRectangularArray matrix ? matrix.Storage : destination as Array) is { } array)
                    {
                        if (RvaFieldFromHandle(vm, handle) is not { } definition)
                        {
                            return false;
                        }

                        var data = vm.RvaFieldData(definition);
                        if (vm.InitializeEnumArray(array, data))
                        {
                            return true;
                        }
                        int count = Buffer.ByteLength(array);
                        if (data.Length < count)
                        {
                            throw new ArgumentException("RVA buffer is too small for the array.");
                        }

                        Buffer.BlockCopy(data, 0, array, 0, count);
                        return true;
                    }
                    break;
                case "System.GC": return TryGarbageCollection(vm, method, args, out result);
                case "System.WeakReference" or "System.WeakReference`1":
                    return TryWeakReference(method, target, args, construct, out result);
                case "System.Exception" when name == "get_HResult" && target is Exception failure:
                    result = failure.HResult; return true;
                case "System.Exception" when name == "get_Message" && target is Exception error:
                    result = error.Message; return true;
                case "System.Exception" when target is Exception sourceError && method.FullName == "System.String System.Exception::get_Source()":
                    result = vm.ExceptionSource(sourceError); return true;
                case "System.Exception" when target is Exception changedSource && method.FullName == "System.Void System.Exception::set_Source(System.String)":
                    changedSource.Source = (string?)args[0]; return true;
                case "System.Exception" when target is Exception help && method.FullName == "System.String System.Exception::get_HelpLink()":
                    result = help.HelpLink; return true;
                case "System.Exception" when target is Exception changedHelp && method.FullName == "System.Void System.Exception::set_HelpLink(System.String)":
                    changedHelp.HelpLink = (string?)args[0]; return true;
            }
            if (TryPrimitive(vm, owner, method, target, args, out result))
            {
                return true;
            }

            if (name == ".ctor" && (args.Length == 0 || args.Length == 1 && args[0] is string or null))
            {
                if (!TryException(owner, args.FirstOrDefault() as string, out var error))
                {
                    return false;
                }

                result = construct ? error : null;
                return true;
            }
            return false;
        }

        public static bool TryGetStaticField(ManagedVm vm, FieldReference field, out object? value)
        {
            if (TryGetEmitOpCode(field, out value)) return true;
            if (field.Name == "InfiniteTimeSpan" && CapabilityType(field.DeclaringType, "System.Threading.Timeout", "System.Threading") &&
                CapabilityType(field.FieldType, "System.TimeSpan"))
            {
                value = Timeout.InfiniteTimeSpan;
                return true;
            }

            if (field.DeclaringType.FullName is "System.Uri" or "System.Net.IPAddress" && TryAddressField(vm, field, out value))
            {
                return true;
            }

            if (vm.Files != null && field.DeclaringType.FullName == "System.IO.Path" && field.FieldType.MetadataType == MetadataType.Char)
            {
                value = field.Name switch
                {
                    "DirectorySeparatorChar" or "AltDirectorySeparatorChar" or "VolumeSeparatorChar" => '/',
                    "PathSeparator" => ':',
                    _ => null
                };
                if (value != null)
                {
                    return true;
                }
            }
            if (ScalarPlatformType(field.DeclaringType) && ScalarPlatformType(field.FieldType))
            {
                switch (field.FullName)
                {
                    case "System.IO.TextWriter System.IO.TextWriter::Null": value = vm.ConsoleStreams.NullWriter(field.FieldType); return true;
                    case "System.IO.TextReader System.IO.TextReader::Null": value = vm.ConsoleStreams.NullReader(field.FieldType); return true;
                    case "System.Guid System.Guid::Empty": value = Guid.Empty; return true;
                    case "System.Decimal System.Decimal::Zero": value = decimal.Zero; return true;
                    case "System.Decimal System.Decimal::One": value = decimal.One; return true;
                    case "System.Decimal System.Decimal::MinusOne": value = decimal.MinusOne; return true;
                    case "System.Decimal System.Decimal::MaxValue": value = decimal.MaxValue; return true;
                    case "System.Decimal System.Decimal::MinValue": value = decimal.MinValue; return true;
                    case "System.TimeSpan System.TimeSpan::Zero": value = TimeSpan.Zero; return true;
                    case "System.TimeSpan System.TimeSpan::MinValue": value = TimeSpan.MinValue; return true;
                    case "System.TimeSpan System.TimeSpan::MaxValue": value = TimeSpan.MaxValue; return true;
                    case "System.Boolean System.BitConverter::IsLittleEndian": value = BitConverter.IsLittleEndian; return true;
                    case "System.ModuleHandle System.ModuleHandle::EmptyHandle": value = default(GuestModuleHandle); return true;
                }
            }
            switch (field.DeclaringType.FullName, field.Name)
            {
                case ("System.Reflection.Module", "FilterTypeName" or "FilterTypeNameIgnoreCase")
                    when ReflectionType(field.DeclaringType, "System.Reflection.Module") && ReflectionType(field.FieldType, TypeFilterName):
                    var filters = NameFilters.GetValue(vm, static machine => new ModuleNameFilters(machine));
                    value = field.Name == "FilterTypeName" ? filters.Exact : filters.IgnoreCase; return true;
                case ("System.String", "Empty"): value = string.Empty; return true;
                case ("System.IO.Path", "DirectorySeparatorChar"): value = Path.DirectorySeparatorChar; return true;
                case ("System.IO.Path", "AltDirectorySeparatorChar"): value = Path.AltDirectorySeparatorChar; return true;
                case ("System.IO.Path", "VolumeSeparatorChar"): value = Path.VolumeSeparatorChar; return true;
                case ("System.IO.Path", "PathSeparator"): value = Path.PathSeparator; return true;
                case ("System.Boolean", "TrueString"): value = bool.TrueString; return true;
                case ("System.Boolean", "FalseString"): value = bool.FalseString; return true;
                case ("System.IntPtr", "Zero"): value = (nint)0; return true;
                case ("System.UIntPtr", "Zero"): value = (nuint)0; return true;
                case ("System.Type", "EmptyTypes") when field.FieldType is ArrayType { IsVector: true } array &&
                    CapabilityType(array.ElementType, "System.Type"):
                    value = vm.EmptyArray(array.ElementType, GenericContext.Empty); return true;
                case ("System.Type", "Missing") or ("System.Reflection.Missing", "Value"): value = System.Reflection.Missing.Value; return true;
                case ("System.DBNull", "Value"): value = DBNull.Value; return true;
                default: value = null; return false;
            }
        }

        public static bool IsInstance(object value, TypeReference closedType)
        {
            if (IsChannelInstance(value, closedType)) return true;
            if (value is DefaultKeyComparer comparer && comparer.Implements(closedType))
            {
                return true;
            }

            if (EmitBuilderType(value) is { } builder && Matches(builder, closedType) ||
                value is IFrameworkValue framework && Matches(framework.Type, closedType) ||
                value is LinqQuery { IteratorType: { } iterator } && Matches(iterator, closedType))
            {
                return true;
            }

            if (CollectionInterface(value, closedType))
            {
                return true;
            }

            return OpenName(closedType) switch
            {
                "System.Object" => true,
                "System.Xml.Linq.XElement" => value is System.Xml.Linq.XElement && IsLinqXml(closedType),
                "System.Xml.Linq.XContainer" => value is System.Xml.Linq.XContainer && IsLinqXml(closedType),
                "System.Xml.Linq.XAttribute" => value is System.Xml.Linq.XAttribute && IsLinqXml(closedType),
                "System.Xml.Linq.XName" => value is System.Xml.Linq.XName && IsLinqXml(closedType),
                StrongBoxInterface => value is GuestStrongBox && CapabilityType(closedType, StrongBoxInterface),
                TaskName => value is GuestTask && TaskContractType(closedType),
                CancellationTokenName => value is CancellationToken or GuestCancellationToken && IsCancellationToken(closedType),
                CancellationRegistrationName => value is GuestCancellationRegistration && IsCancellationRegistration(closedType),
                "System.AssemblyLoadEventArgs" => value is GuestAssemblyLoadArgs,
                "System.Reflection.Assembly" => value is GuestAssembly or CoreLibraryAssembly,
                "System.ModuleHandle" => value is GuestModuleHandle && ScalarPlatformType(closedType),
                "System.RuntimeTypeHandle" => value is VmTypeHandle && ScalarPlatformType(closedType),
                "System.RuntimeMethodHandle" => value is GuestMethodHandle && ScalarPlatformType(closedType),
                "System.RuntimeFieldHandle" => value is GuestFieldHandle or FieldReference && ScalarPlatformType(closedType),
                "System.AppDomain" => value is GuestDomain,
                "System.AppDomainSetup" => value is GuestDomainSetup,
                "System.Reflection.Module" => value is GuestModule or PackageAssemblies.ResourceModule,
                "System.Diagnostics.StackFrame" => value is GuestStackFrame,
                "System.Diagnostics.Stopwatch" => value is System.Diagnostics.Stopwatch,
                "System.Threading.Thread" => value is GuestThreadInfo,
                "System.Threading.WaitHandle" or "System.Threading.EventWaitHandle" when WaitType(closedType) =>
                    value is WaitEvent e && e.Type.FullName != "System.Threading.ManualResetEventSlim",
                EndPointName when value is EndpointValue => IsIpType(closedType, EndPointName),
                "System.IDisposable" when value is TcpListenerValue => CapabilityType(closedType, "System.IDisposable"),
                "System.IDisposable" when value is WaitEvent => true,
                "System.IDisposable" when value is GuestCancellationSource or GuestCancellationRegistration or GuestSemaphore =>
                    CapabilityType(closedType, "System.IDisposable"),
                "System.IAsyncDisposable" when value is GuestCancellationRegistration =>
                    CapabilityType(closedType, "System.IAsyncDisposable"),
                "System.Diagnostics.StackTrace" => value is GuestStackTrace,
                "System.DateTime" => value is DateTime && ScalarPlatformType(closedType),
                "System.DateTimeOffset" => value is DateTimeOffset && ScalarPlatformType(closedType),
                OSPlatformName => value is System.Runtime.InteropServices.OSPlatform && IsOSPlatformType(closedType),
                "System.Index" => value is Index && IsIndexOrRange(closedType),
                "System.Range" => value is Range && IsIndexOrRange(closedType),
                ParameterModifierName => value is System.Reflection.ParameterModifier && IsParameterModifier(closedType),
                "System.IEquatable`1" when closedType is GenericInstanceType { GenericArguments.Count: 1 } contract &&
                    ScalarPlatformType(contract) && IsIndexOrRange(contract.GenericArguments[0]) =>
                    IsInstance(value, contract.GenericArguments[0]),
                "System.IEquatable`1" when value is MemoryView memory => IsFrameworkGeneric(closedType, "System.IEquatable`1", memory.Type),
                "System.IEquatable`1" when value is SegmentView segment => IsFrameworkGeneric(closedType, "System.IEquatable`1", segment.Type),
                "System.IDisposable" when value is SegmentCursor => CapabilityType(closedType, "System.IDisposable"),
                "System.Globalization.NumberFormatInfo" => value is System.Globalization.NumberFormatInfo,
                "System.Globalization.DateTimeFormatInfo" => value is System.Globalization.DateTimeFormatInfo,
                "System.Runtime.CompilerServices.ITuple" => value is GuestTuple or ReferenceTuple,
                "System.Reflection.AssemblyName" => value is System.Reflection.AssemblyName,
                "System.Version" => value is Version && ScalarPlatformType(closedType),
                "System.ValueType" => value is ValueType,
                DictionaryEntryName => value is System.Collections.DictionaryEntry && IsDictionaryEntry(closedType),
                "System.String" => value is string,
                "System.Char" => value is char,
                "System.Boolean" => value is bool,
                "System.SByte" => value is sbyte,
                "System.Byte" => value is byte,
                "System.Int16" => value is short,
                "System.UInt16" => value is ushort,
                "System.Int32" => value is int,
                "System.UInt32" => value is uint,
                "System.Int64" => value is long,
                "System.UInt64" => value is ulong,
                "System.UIntPtr" => value is nuint,
                "System.IntPtr" => value is nint,
                "System.Single" => value is float,
                "System.Double" => value is double,
                "System.Half" => value is Half && IsWideNumericType(closedType),
                "System.Int128" => value is Int128 && IsWideNumericType(closedType),
                "System.UInt128" => value is UInt128 && IsWideNumericType(closedType),
                BigIntegerName => value is System.Numerics.BigInteger && IsBigIntegerType(closedType),
                "System.Guid" => value is Guid && ScalarPlatformType(closedType),
                "System.IO.Stream" => value is MemoryBuffer or CompressionBuffer or NetworkStreamValue && ScalarPlatformType(closedType),
                "System.IAsyncDisposable" when value is MemoryBuffer or NetworkStreamValue => CapabilityType(closedType, "System.IAsyncDisposable"),
                "System.IDisposable" when value is TcpClientValue or NetworkStreamValue or SocketValue => CapabilityType(closedType, "System.IDisposable"),
                "System.IO.TextWriter" => value is TextBuffer && ScalarPlatformType(closedType),
                "System.IO.TextReader" => value is ReaderBuffer && ScalarPlatformType(closedType),
                "System.IDisposable" when value is MemoryBuffer or CompressionBuffer or ConsoleBuffer or TextBuffer or ReaderBuffer or BinaryOutput or BinaryInput => true,
                "System.ObjectDisposedException" => value is ObjectDisposedException,
                "System.Decimal" => value is decimal && ScalarPlatformType(closedType),
                "System.Text.Encoding" => value is System.Text.Encoding && ScalarPlatformType(closedType),
                "System.Text.UTF8Encoding" => value is System.Text.UTF8Encoding && ScalarPlatformType(closedType),
                "System.Text.DecoderFallback" => value is System.Text.DecoderFallback && ScalarPlatformType(closedType),
                "System.Text.EncoderFallback" => value is System.Text.EncoderFallback && ScalarPlatformType(closedType),
                "System.Text.Rune" => value is Rune && ScalarPlatformType(closedType),
                "System.TimeSpan" => value is TimeSpan && ScalarPlatformType(closedType),
                "System.Globalization.CultureInfo" or "System.IFormatProvider" => value is System.Globalization.CultureInfo && ScalarPlatformType(closedType),
                "System.Array" => value is Array,
                "System.Delegate" or "System.MulticastDelegate" => value is BclDelegate,
                "System.Type" => value is BclType,
                ReflectionBinderName => IsDefaultBinder(value) && CapabilityType(closedType, ReflectionBinderName, "System.Reflection"),
                "System.DefaultBinder" => IsDefaultBinder(value) && CapabilityType(closedType, "System.DefaultBinder"),
                "System.RuntimeType" or "System.Reflection.TypeInfo" or "System.Reflection.IReflectableType" =>
                    value is BclType { Signature: null } && CapabilityType(closedType, closedType.FullName, "System.Reflection"),
                "System.Reflection.ParameterInfo" => value is BclParameter or MappedParameter,
                "System.Reflection.CustomAttributeData" => value is BclAttributeData,
                "System.Reflection.CustomAttributeNamedArgument" => value is BclNamedArgument,
                "System.Reflection.CustomAttributeTypedArgument" => value is BclAttributeArgument,
                "System.Reflection.FieldInfo" => value is BclField,
                "System.Reflection.MethodBody" => value is GuestBody,
                "System.Reflection.LocalVariableInfo" => value is GuestLocal,
                "System.Reflection.ExceptionHandlingClause" => value is GuestClause,
                "System.Reflection.EventInfo" => value is GuestEvent,
                "System.Reflection.MethodInfo" => value is BclMethod { Metadata.IsConstructor: false } or MappedMethod { IsConstructor: false },
                "System.Reflection.ConstructorInfo" => value is BclMethod { Metadata.IsConstructor: true } or MappedMethod { IsConstructor: true },
                "System.Reflection.MethodBase" => value is BclMethod or MappedMethod,
                "System.Reflection.PropertyInfo" => value is BclProperty or BoundProperty,
                "System.Reflection.MemberInfo" => value is BclMethod or MappedMethod or BclField or BclProperty or BoundProperty or BclType or GuestEvent,
                "System.Reflection.AmbiguousMatchException" => value is System.Reflection.AmbiguousMatchException,
                "System.Reflection.InvalidFilterCriteriaException" => value is System.Reflection.InvalidFilterCriteriaException,
                "System.Reflection.ReflectionTypeLoadException" => value is System.Reflection.ReflectionTypeLoadException,
                "System.Runtime.AmbiguousImplementationException" => PortableExceptionKinds.IsAmbiguous(value),
                "System.EntryPointNotFoundException" => value is EntryPointNotFoundException,
                "System.BadImageFormatException" => value is BadImageFormatException,
                "System.TypeLoadException" => value is TypeLoadException,
                RuntimeWrappedExceptionName => PortableExceptionKinds.TryWrappedPayload(value, out _) &&
                    CapabilityType(closedType, RuntimeWrappedExceptionName),
                "System.IO.FileNotFoundException" => value is FileNotFoundException,
                "System.IO.FileLoadException" => value is FileLoadException,
                "System.Runtime.InteropServices.StructLayoutAttribute" => value is System.Runtime.InteropServices.StructLayoutAttribute,
                "System.Runtime.InteropServices.FieldOffsetAttribute" => value is System.Runtime.InteropServices.FieldOffsetAttribute,
                "System.Attribute" => value is Attribute or AssemblyTextAttribute,
                "System.IO.IOException" => value is IOException,
                "System.IO.InvalidDataException" => value is InvalidDataException && ScalarPlatformType(closedType),
                "System.IO.EndOfStreamException" => value is EndOfStreamException,
                SocketExceptionName => value is System.Net.Sockets.SocketException && IsFrameworkErrorType(closedType, SocketExceptionName),
                Win32ExceptionName => value is System.ComponentModel.Win32Exception && IsFrameworkErrorType(closedType, Win32ExceptionName),
                ExternalExceptionName => value is System.Runtime.InteropServices.ExternalException && IsFrameworkErrorType(closedType, ExternalExceptionName),
                "System.UnauthorizedAccessException" => value is UnauthorizedAccessException,
                "System.ApplicationException" => value is ApplicationException,
                "System.Threading.SemaphoreFullException" => value is SemaphoreFullException &&
                    CapabilityType(closedType, "System.Threading.SemaphoreFullException", "System.Threading"),
                "System.Runtime.ExceptionServices.ExceptionDispatchInfo" => value is GuestDispatchInfo,
                "System.FieldAccessException" => value is FieldAccessException,
                "System.MethodAccessException" => value is MethodAccessException && IsFrameworkErrorType(closedType, closedType.FullName),
                "System.Reflection.TargetException" => value is System.Reflection.TargetException,
                "System.Reflection.TargetParameterCountException" => value is System.Reflection.TargetParameterCountException,
                "System.Reflection.TargetInvocationException" => value is System.Reflection.TargetInvocationException,
                "System.TypeInitializationException" => value is TypeInitializationException,
                "System.MissingMethodException" => value is MissingMethodException,
                "System.MissingFieldException" => value is MissingFieldException,
                "System.MissingMemberException" => value is MissingMemberException,
                "System.AccessViolationException" => value is AccessViolationException,
                "System.Runtime.InteropServices.InvalidOleVariantTypeException" => value is System.Runtime.InteropServices.InvalidOleVariantTypeException,
                "System.MemberAccessException" => value is MemberAccessException,
                "System.Exception" => value is Exception,
                "System.SystemException" => value is SystemException,
                "System.Security.SecurityException" => value is System.Security.SecurityException &&
                    IsFrameworkErrorType(closedType, "System.Security.SecurityException"),
                "System.Security.VerificationException" => value is System.Security.VerificationException &&
                    CapabilityType(closedType, "System.Security.VerificationException"),
                "System.InvalidOperationException" => value is InvalidOperationException,
                "System.ArgumentException" => value is ArgumentException,
                "System.Globalization.CultureNotFoundException" => value is System.Globalization.CultureNotFoundException,
                "System.ArgumentNullException" => value is ArgumentNullException,
                JsonExceptionName => value is System.Text.Json.JsonException && JsonContract(closedType, JsonExceptionName),
                "System.OperationCanceledException" => value is OperationCanceledException,
                "System.Threading.Tasks.TaskCanceledException" => value is TaskCanceledException,
                "System.AggregateException" => value is AggregateException,
                "System.ArgumentOutOfRangeException" => value is ArgumentOutOfRangeException,
                "System.IndexOutOfRangeException" => value is IndexOutOfRangeException,
                "System.ArrayTypeMismatchException" => value is ArrayTypeMismatchException,
                "System.RankException" => value is RankException,
                "System.NullReferenceException" => value is NullReferenceException,
                "System.InvalidCastException" => value is InvalidCastException,
                "System.ArithmeticException" => value is ArithmeticException,
                "System.OverflowException" => value is OverflowException,
                "System.DivideByZeroException" => value is DivideByZeroException,
                "System.FormatException" => value is FormatException,
                "System.NotSupportedException" => value is NotSupportedException,
                "System.PlatformNotSupportedException" => value is PlatformNotSupportedException,
                "System.InsufficientExecutionStackException" => value is InsufficientExecutionStackException,
                "System.NotImplementedException" => value is NotImplementedException,
                "System.Diagnostics.UnreachableException" => PortableExceptionKinds.IsUnreachable(value),
                "System.Collections.Generic.KeyNotFoundException" => value is KeyNotFoundException,
                _ => false
            };
        }

        private static bool TryException(string owner, string? message, out Exception? error)
        {
            error = owner switch
            {
                "System.Exception" => new Exception(message),
                "System.IO.IOException" => new IOException(message),
                "System.IO.InvalidDataException" => new InvalidDataException(message),
                "System.InvalidOperationException" => new InvalidOperationException(message),
                "System.ArgumentException" => new ArgumentException(message),
                "System.ArgumentNullException" => new ArgumentNullException(message),
                "System.MissingMethodException" => message == null ? new MissingMethodException() : new MissingMethodException(message),
                "System.MissingFieldException" => message == null ? new MissingFieldException() : new MissingFieldException(message),
                "System.Reflection.AmbiguousMatchException" => message == null
                    ? new System.Reflection.AmbiguousMatchException() : new System.Reflection.AmbiguousMatchException(message),
                "System.OperationCanceledException" => new OperationCanceledException(message),
                "System.ArgumentOutOfRangeException" => new ArgumentOutOfRangeException(message),
                "System.IndexOutOfRangeException" => new IndexOutOfRangeException(message),
                "System.NullReferenceException" => new NullReferenceException(message),
                "System.InvalidCastException" => new InvalidCastException(message),
                "System.ArithmeticException" => new ArithmeticException(message),
                "System.OverflowException" => new OverflowException(message),
                "System.DivideByZeroException" => new DivideByZeroException(message),
                "System.FormatException" => new FormatException(message),
                "System.NotSupportedException" => new NotSupportedException(message),
                "System.NotImplementedException" => new NotImplementedException(message),
                "System.Collections.Generic.KeyNotFoundException" => new KeyNotFoundException(message),
                _ => null
            };
            return error is not null;
        }

        private static string FormatValue(ManagedVm vm, object? value) => value switch
        {
            null => string.Empty,
            GuestObject guest => ReflectionDisplayName(guest.Type),
            GuestRectangularArray matrix => ReflectionDisplayName(matrix.Type),
            GuestModule module => module.Definition.Name,
            PackageAssemblies.ResourceModule resource => resource.Name,
            GuestStackTrace or GuestStackFrame or GuestUri or AddressValue or EndpointValue => value.ToString()!,
            DefaultReflectionBinder => "System.DefaultBinder",
            System.Numerics.BigInteger number => FormatBigInteger(vm, number, null, vm.Profile.CurrentCulture),
            CancellationToken or GuestCancellationToken => CancellationTokenName,
            GuestCancellationRegistration => CancellationRegistrationName,
            System.Reflection.ParameterModifier => ParameterModifierName,
            object sentinel when ReferenceEquals(sentinel, EmptyFieldBindingValue) => string.Empty,
            BoundEnumConstant item => BoundEnumText(item.Type, item.Number) ?? item.Number.ToString(vm.Profile.CurrentCulture),
            IFrameworkValue framework => ReflectionDisplayName(framework.Type),
            System.Runtime.InteropServices.OSPlatform platform => platform.ToString(),
            string or char or bool or Rune or Index or System.Range or Version => value.ToString()!,
            IFormattable scalar when value is byte or sbyte or short or ushort or int or uint or long or ulong or Int128 or UInt128
                or Half or float or double or decimal or Guid or DateTime or DateTimeOffset
                or TimeSpan or nint or nuint => scalar.ToString(null, vm.Profile.CurrentCulture),
            IFormattable scalar when PortableHostUtilities.IsDateOrTimeOnly(value) => scalar.ToString(null, vm.Profile.CurrentCulture),
            Array array when vm.ArrayElementType(array) is { } element => ReflectionDisplayName(element) + "[]",
            Array array => array.ToString()!,
            _ => "System.Object"
        };
    }
}
