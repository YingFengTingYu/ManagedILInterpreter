using System.Diagnostics;
using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm(string name, IlLimits limits, RuntimeProfile profile,
        System.Reflection.AssemblyName? hostContract = null) : IDisposable
    {
        private sealed class TypeState
        {
            public readonly Dictionary<FieldDefinition, object?> Fields = [];
            public Exception? Failure;
        }

        private static readonly IlLimits FrameworkBootstrapLimits = new(1_000_000, TimeSpan.FromSeconds(30));
        private readonly PackageAssemblies assemblies = new(hostContract, profile.Framework);
        internal PackageAssemblies Assemblies => assemblies;
        internal AssemblyDefinition? EntryAssembly { get; private set; }
        private CoreClrBindings? runtimeBindings;
        internal int GuestPointerSize => Bindings?.PointerSize ?? IntPtr.Size;
        internal CoreClrBindings? Bindings => runtimeBindings ??= profile.Framework?.Bind(this);
        internal void Trace(IlExecutionKind kind, MethodDefinition method, string? detail = null) =>
            profile.Trace?.Invoke(new(kind, method.Module.Assembly.Name.FullName, method.FullName, detail));
        internal VmFaultException FrameworkFailure(MethodDefinition method, IlExecutionKind kind, string detail)
        {
            Trace(kind, method, detail);
            return new VmFaultException($"{kind}: {method.Module.Assembly.Name.FullName}: {method.FullName}: {detail}") { Traced = true };
        }

        internal bool TryReadRuntimeField(FieldReference field, TypeReference owner, object target, out object? result)
        {
            result = null;
            return Bindings != null && FindGuestType(owner) is { } type && assemblies.IsFrameworkImage(type.Module) &&
                Bindings.TryReadField(Field(field, owner).Field, target, out result);
        }

        internal VmReference? RuntimeFieldAddress(FieldReference field, TypeReference owner, object? target)
        {
            if (Bindings == null || FindGuestType(owner) is not { } type || !assemblies.IsFrameworkImage(type.Module)) return null;
            return Bindings.FieldAddress(Field(field, owner).Field, target);
        }

        internal RuntimeProfile Profile => profile;
        private readonly Dictionary<string, TypeState> statics = new(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<PackageAssemblies, Dictionary<string, TypeState>> scopedStatics = new();
        private readonly ConditionalWeakTable<Array, TypeReference> arrayTypes = new();
        internal readonly Dictionary<string, WeakReference<ManagedBcl.BclType>> ReflectedTypes = new(StringComparer.Ordinal);
        private readonly AssemblyTypeCache<string, ManagedBcl.BclType> reflectedTypeRoots = new();
        private int depth;
        private long instructions;
        internal long InstructionCount => instructions;
        internal long TotalInstructions { get; private set; }
        private long started;
        internal string Name => name;
        protected bool DrainingFinalizers => drainingFinalizers;
        internal virtual bool HostCallsSuppressed => false;
        internal virtual void WithoutHostCalls(Action callback) => callback();
        protected virtual string? HostImport(MethodDefinition method) => null;
        protected virtual object? InvokeHostMember(MethodReference method, object?[] values) =>
            throw new VmFaultException($"Unmapped host member '{method.FullName}'.");
        protected virtual object? InvokeImport(MethodDefinition method, string? id, object?[] values) =>
            throw MissingImport(method);
        protected virtual void ValidateNativeImport(MethodDefinition method) => throw MissingImport(method);
        protected static VmFaultException MissingImport(MethodDefinition method) =>
            new($"Unregistered native/runtime import '{method.FullName}' in '{method.Module.Assembly.Name.FullName}'.");

        internal void RootReflectedType(string key, ManagedBcl.BclType type) =>
            reflectedTypeRoots.For(type.Metadata).Add(key, type);

        internal AssemblyDefinition Open(IlPackage package, IReadOnlyList<IlPackage> libraries) => Open(package, libraries, null);

        internal AssemblyDefinition Open(IlPackage package, IReadOnlyList<IlPackage> libraries, IlCompatibilityReport? report)
        {
            EntryFile = package.EntryPoint;
            if (profile.PackageFileSystem)
            {
                Files = new ManagedBcl.PackageFiles(package, profile.MountedResources);
            }

            var assembly = assemblies.Open(package, libraries, report);
            if (report == null && Bindings is { } bindings)
            {
                // Bootstrap only the signed framework. Entry and library code first runs under the caller's limits.
                var guestLimits = limits;
                try { limits = FrameworkBootstrapLimits; bindings.InitializeSession(); }
                finally { limits = guestLimits; }
            }
            // A class library selected by the host has no CLI process entry point.
            EntryAssembly = assembly.EntryPoint != null ? assembly : null;
            return assembly;
        }

        internal object? Boundary(object? value) => value is null or string or bool or sbyte or byte or short
            or ushort or int or uint or long or ulong or float or double ? PublishString(value) :
            throw new InvalidCastException($"A mod cannot pass '{value.GetType().Name}' across the game boundary.");

        public void Tick()
        {
            TotalInstructions++;
            if (++instructions > limits.MaximumInstructions)
            {
                throw new VmLimitException($"Managed mod '{Name}' exceeded its execution budget of {limits.MaximumInstructions} instructions.");
            }

            if ((instructions & 255) == 0 && Stopwatch.GetElapsedTime(started) > limits.MaximumDuration)
            {
                throw new VmLimitException($"Managed mod '{Name}' exceeded its execution budget of {limits.MaximumDuration} at {instructions} instructions.");
            }
        }

        private void BeginTurn()
        {
            started = Stopwatch.GetTimestamp();
            instructions = 0;
            stackBytes = 0;
        }

        public object? Call(MethodReference method, GenericContext generics, object? target, object?[] args,
            bool virtualCall = false, TypeReference? constrained = null, MethodDefinition? reflectedDefinition = null)
        {
            if (depth == 0)
            {
                BeginTurn();
            }
            if (depth >= limits.MaximumCallDepth)
            {
                throw new VmLimitException($"Managed mod call depth exceeded the configured limit of {limits.MaximumCallDepth}.");
            }
            CheckHostStack();

            depth++;
            bool outermost = depth == 1;
            try
            {
                if (depth == 1)
                {
                    RunPendingFinalizers();
                }

                List<TailCoercion>? coercions = null;
                while (true)
                {
                    var result = DispatchCall(method, generics, target, args, virtualCall, constrained, reflectedDefinition);
                    if (result is not TailTransfer transfer)
                    {
                        if (coercions != null)
                        {
                            for (int i = coercions.Count - 1; i >= 0; i--)
                            {
                                result = ConvertValue(result, coercions[i].Type, GenericContext.Empty);
                            }
                        }

                        return result;
                    }
                    transfer.Coercion?.Accumulate(coercions ??= []);
                    (method, generics, target, args, virtualCall, constrained) = transfer;
                    reflectedDefinition = transfer.Definition;
                }
            }
            catch (Exception error) when (outermost)
            {
                PublishExceptionTrace(error);
                throw;
            }
            finally { depth--; }
        }

        private object? DispatchCall(MethodReference method, GenericContext generics, object? target, object?[] args,
            bool virtualCall, TypeReference? constrained, MethodDefinition? reflectedDefinition)
        {
            Tick();
            if (profile.Framework == null && ManagedBcl.IsMalformedInvocationListFactory(method))
            {
                throw new VmFaultException($"Unsupported mod call '{method.FullName}'.");
            }

            var owner = ResolveType(method.DeclaringType, generics);
            bool vararg = IsVarArg(method);
            if (vararg && (reflectedDefinition != null || FindGuestType(owner) is not { } varargOwner ||
                ManagedBcl.IsFrameworkMetadata(varargOwner)))
            {
                throw new NotSupportedException("Variable-argument calls require an interpreted CIL call site and target.");
            }
            if (owner is ArrayType shape)
            {
                return CallArrayMethod(shape, method, generics, target, args);
            }

            var bindings = Bind(method, generics, owner);
            int fixedCount = vararg ? FixedArgumentCount(method) : method.Parameters.Count;
            var values = Arguments(method, bindings, args, fixedCount);
            if (profile.Framework == null && PackageAssemblies.IsFramework(PackageAssemblies.Scope(owner)))
            {
                if (ManagedBcl.IsSpanCast(method))
                {
                    return ManagedBcl.CastSpan(this, method, bindings, values);
                }
                if (ManagedBcl.IsSpanReference(method))
                {
                    return ManagedBcl.SpanReference(this, method, bindings, values);
                }

                if (IsHandleApi(method))
                {
                    return HandleApi(method, target, values);
                }

                if (IsHeapApi(method))
                {
                    return HeapApi(method, values);
                }
                if (IsArrayDataReferenceApi(method))
                {
                    return ArrayDataReference(method, bindings, values[0]);
                }
                if (ManagedBcl.IsUnsafeUnbox(method))
                {
                    var boxedType = ResolveType(((GenericInstanceMethod)method).GenericArguments[0], generics);
                    if (!boxedType.IsValueType || NullableElement(boxedType) != null || ManagedBcl.IsSpanLikeType(boxedType) ||
                        boxedType.MetadataType == MetadataType.TypedByReference)
                        throw new VmFaultException($"Invalid Unsafe.Unbox type '{boxedType.FullName}'.");
                    return Unbox(values[0], boxedType, GenericContext.Empty).Typed(boxedType);
                }
            }
            if (profile.Framework == null && method.Name == ".ctor" && target is VmReference nativeSlot &&
                owner.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr &&
                ManagedBcl.TryNativeInteger(method, null, values, out var initializedInteger))
            {
                nativeSlot.Value = initializedInteger;
                return null;
            }
            if (profile.Framework == null && NullableElement(owner) is { } underlying)
            {
                return CallNullable(method, underlying, target, values);
            }
            if (profile.Framework == null && constrained is not null && NullableElement(ResolveType(constrained, generics)) is { } constrainedElement &&
                owner.MetadataType == MetadataType.Object && method.Name is "ToString" or "GetHashCode" or "Equals")
            {
                return CallNullable(method, constrainedElement, target, values);
            }
            var receiver = target is VmReference reference ? reference.Value : target;
            var instanceConstraint = profile.Framework != null && method.HasThis && constrained != null
                ? ResolveType(constrained, generics) : null;
            bool constrainedReference = instanceConstraint is { IsValueType: false };
            if (profile.Framework == null && constrained != null && receiver is int number && method.Name == "ToString" && values.Length == 0 &&
                method.ReturnType.MetadataType == MetadataType.String && ManagedBcl.BoundEnumText(ResolveType(constrained, generics), number) is { } enumName)
            {
                return enumName;
            }

            if (virtualCall && receiver is null)
            {
                throw new NullReferenceException();
            }

            var declared = FindGuestType(owner);
            ManagedBcl.RequireFinishedType(declared);
            // A reflected definition is already bound. Two overloads can have identical
            // parameter types after substitution, for example M<T>(int) and M<T>(T).
            var exact = reflectedDefinition == null ? (declared == null ? null : FindMethod(method, owner))
                : (Method: reflectedDefinition, Type: owner);
            if (!method.HasThis && constrained != null)
            {
                var runtime = ResolveType(constrained, generics);
                exact = StaticInterfaceTarget(method, owner, runtime);
                if (profile.Framework == null && ManagedBcl.IsFrameworkMetadata(exact.Value.Method.DeclaringType) && FindGuestType(runtime) == null &&
                    ManagedBcl.TryFrameworkStaticInterface(this, runtime, CloseForBinding(method, owner, bindings), values, out var scalarResult))
                {
                    return scalarResult;
                }
            }
            else if (virtualCall && Bindings != null && receiver is Array vector && ArrayElementType(vector) is { } element &&
                owner is GenericInstanceType contract && exact is { Method.DeclaringType.IsInterface: true } slot &&
                assemblies.IsFrameworkImage(slot.Method.Module) && HasGenericArrayInterfaceMap(new ArrayType(element), contract))
            {
                var adapter = Bindings.ArrayInterfaceTarget(slot.Method, contract);
                Trace(IlExecutionKind.RuntimeBinding, slot.Method, "vector interface dispatch");
                return Call(adapter, GenericContext.Empty, vector, values);
            }
            else if (virtualCall && Bindings != null && receiver is Array && exact is { Method.IsVirtual: true })
            {
                exact = ResolveVirtualMethod(method, owner, assemblies.CoreType("System.Array"), exact);
            }
            else if (virtualCall && receiver is GuestObject instance)
            {
                exact = ResolveVirtualMethod(method, owner, instance.Type, exact);
            }

            else if (virtualCall && profile.Framework != null && exact is { Method.IsVirtual: true } && receiver != null)
            {
                // A constrained call through a reference slot still dispatches on its contents.
                // For a value slot the constraint also describes scalars whose storage is shared.
                var runtime = instanceConstraint is { IsValueType: true } valueType
                    ? valueType : ManagedBcl.RuntimeTypeOf(this, owner.Module, receiver);
                if (runtime != null)
                    exact = ResolveVirtualMethod(method, owner, ResolveType(runtime, GenericContext.Empty), exact);
            }

            // The framework catalog identifies slots but supplies no executable bodies.
            // Only a guest override or the ordinary framework binding may run.
            (MethodDefinition Method, TypeReference Type)? frameworkTarget = null;
            if (exact is { } metadata && ManagedBcl.IsFrameworkMetadata(metadata.Method.DeclaringType))
            {
                frameworkTarget = metadata;
                exact = null;
            }

            var scope = PackageAssemblies.Scope(owner);
            if (declared == null && exact == null && assemblies.IsHostContract(scope))
            {
                return InvokeHostMember(method, values);
            }
            // BCL methods only see recognized framework identities (or runtime delegate stubs).
            if (exact is { } delegateStub && IsDelegateStub(delegateStub.Method))
            {
                InitializeModule(delegateStub.Method.Module);
            }
            if (profile.Framework == null && exact is { } factory && IsObjectArrayDelegateFactory(factory.Method))
            {
                return ManagedBcl.CreateObjectArrayDelegate(this, factory.Method, values);
            }
            if (profile.Framework == null && !vararg && (exact == null && PackageAssemblies.IsFramework(scope) || PackageAssemblies.IsFSharp(scope)
                || exact is { } implementation && IsDelegateStub(implementation.Method))
                && ManagedBcl.TryInvoke(this, CloseForBinding(method, owner, bindings), bindings,
                    method.Name == ".ctor" || receiver is ManagedBcl.GuestTuple && method.Name is "GetHashCode" or "ToString" ||
                    owner.FullName is ManagedBcl.InterpolationHandlerName or ManagedBcl.BuilderHandlerName ||
                    ManagedBcl.IsDictionaryEntry(owner) ||
                    ManagedBcl.IsInvocationListEnumerator(owner) || ManagedBcl.IsArgumentIterator(owner)
                        ? target : receiver, values, false, out var result))
            {
                return result;
            }

            if (profile.Framework == null && frameworkTarget is { } platformMethod &&
                TryInvokeFrameworkInterfaceTarget(platformMethod.Method, platformMethod.Type, bindings.Methods, receiver, values, out result))
            {
                return result;
            }

            if (profile.Framework == null && frameworkTarget is { } platformDefault && ManagedBcl.FrameworkForwardedCall(platformDefault.Method,
                GenericContext.For(platformDefault.Type) with { Methods = bindings.Methods }) is { } forwarded)
            {
                return Call(forwarded.Site, GenericContext.Empty, null, values, false, constrained: forwarded.Constraint);
            }
            if (profile.Framework == null && frameworkTarget is { } utf8Default &&
                (ManagedBcl.TryFrameworkUtf8ParseDefault(this, utf8Default.Method, utf8Default.Type, values, out result) ||
                 ManagedBcl.TryFrameworkUtf8FormatDefault(this, utf8Default.Method, receiver, constrained != null, values, out result)))
            {
                return result;
            }

            if (profile.Framework != null && exact is { } stub && IsDelegateStub(stub.Method) &&
                ManagedBcl.TryDelegate(this, CloseForBinding(method, owner, bindings), bindings, receiver, values, false, out result))
            {
                Trace(IlExecutionKind.RuntimeBinding, stub.Method, "CLI delegate");
                return result;
            }
            if (exact is not { } selected)
            {
                if (profile.Framework != null)
                {
                    profile.Trace?.Invoke(new(IlExecutionKind.Unimplemented, scope.FullName, method.FullName, "missing method or virtual implementation"));
                    throw new VmFaultException($"Missing member or virtual implementation '{method.FullName}' in '{scope.FullName}'.");
                }
                throw new VmFaultException($"Unsupported mod call '{method.FullName}'.");
            }

            var def = selected.Method;
            bool frameworkMethod = assemblies.IsFrameworkImage(def.Module);
            if (frameworkMethod && Bindings is { } frameworkBindings && frameworkBindings.TryCall(def, bindings, receiver, values, out result))
            {
                Trace(IlExecutionKind.RuntimeBinding, def);
                return result;
            }
            if (frameworkMethod && HasIntrinsicStub(def))
                throw FrameworkFailure(def, IlExecutionKind.Unimplemented, "unbound CLR intrinsic");
            if (profile.Framework != null && (def.IsInternalCall || def.IsPInvokeImpl || !def.HasBody))
                throw FrameworkFailure(def, IlExecutionKind.Unimplemented, "unbound runtime method");
            bool runtimeAsync = IsRuntimeAsync(def);
            if (runtimeAsync)
            {
                ValidateMethodBody(def);
            }
            if (vararg != IsVarArg(def) || vararg && (!def.HasBody || !def.IsIL || !def.IsManaged || def.IsPInvokeImpl ||
                def.IsInternalCall || HostImport(def) != null))
            {
                throw new NotSupportedException("Variable-argument calls require an interpreted CIL call site and target.");
            }
            if (assemblies.IsStreamModule(def.Module) && !validation.GetOrCreateValue(def).Reachable)
            {
                CheckReachableMethods([def]);
            }

            var frame = GenericContext.For(selected.Type) with { Methods = bindings.Methods };
            // A direct CLI call can enter an IL reference-type method with null this.
            // The first dereference checks it. callvirt has already checked the receiver.
            if (!def.IsStatic && receiver is null && (def.DeclaringType.IsValueType || !def.HasBody))
            {
                throw new NullReferenceException();
            }

            if ((profile.Framework == null || !def.DeclaringType.IsBeforeFieldInit) &&
                (def.IsStatic && def.Name != ".cctor" || def.IsConstructor && !def.IsStatic))
            {
                Initialize(selected.Type);
            }
            else if (!(def.IsConstructor && ManagedBcl.IsModuleGlobalType(def.DeclaringType)))
            {
                InitializeModule(def.Module);
            }

            var import = HostImport(def);
            if (import != null || def.IsPInvokeImpl || def.IsInternalCall)
            {
                return ConvertValue(InvokeImport(def, import, values), def.ReturnType, frame);
            }
            if (!def.HasBody)
            {
                throw new VmFaultException($"Unsupported native, abstract or runtime method '{def.FullName}'.");
            }

            if (def.DeclaringType.IsValueType && !def.IsStatic)
            {
                if (constrainedReference)
                    target = Unbox(receiver, selected.Type, GenericContext.Empty).Typed(selected.Type);
                else if (target is not VmReference)
                    target = new VmReference(() => receiver, v => receiver = v);
            }
            else if (!def.DeclaringType.IsValueType)
            {
                // A constrained value-type call with no struct implementation invokes the
                // interface default on a box. An interface call on an existing box reuses it.
                target = constrained != null && !constrainedReference && def.DeclaringType.IsInterface && receiver is GuestObject { IsStruct: true }
                    ? Copy(receiver) : receiver;
            }

            if (!runtimeAsync)
            {
                ValidateMethodBody(def);
            }
            var optional = vararg ? VariableArguments(method, generics, args, fixedCount) : null;
            if (profile.Framework == null && def.Name is ("GetExtensionOperator" or "GetOperatorMapping" or "GetExtensionMembers") &&
                TryOperatorLookup(def, receiver, values, out var lookup)) return lookup;
            var memo = frameworkMethod ? Bindings!.MemoizeIl(def, receiver, values) : default;
            if (memo.Hit)
            {
                Trace(IlExecutionKind.FrameworkCacheHit, def);
                return memo.Value;
            }
            Trace(frameworkMethod ? IlExecutionKind.FrameworkIL : IlExecutionKind.GuestIL, def);
            try
            {
                var outcome = IlMachine.Execute(this, def, frame, target, values, optional);
                if (outcome is TailTransfer) return outcome;
                var converted = ConvertValue(outcome, def.ReturnType, frame);
                memo.Remember?.Invoke(converted);
                return converted;
            }
            catch (VmFaultException error) when (Bindings != null && !error.Traced)
            {
                Trace(IlExecutionKind.Unimplemented, def, error.Message);
                error.Traced = true;
                throw;
            }
        }

        private static bool HasIntrinsicStub(MethodDefinition method) =>
            method.HasBody && method.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IntrinsicAttribute") &&
            (method.Body.Instructions is [.., { OpCode.Code: Mono.Cecil.Cil.Code.Newobj, Operand: MethodReference { DeclaringType.FullName: "System.PlatformNotSupportedException" or "System.InvalidOperationException" } }, { OpCode.Code: Mono.Cecil.Cil.Code.Throw }] &&
                !method.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ret) ||
             !method.Body.Instructions.Any(i => i.OpCode.FlowControl is Mono.Cecil.Cil.FlowControl.Branch or Mono.Cecil.Cil.FlowControl.Cond_Branch) &&
             method.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Call &&
                i.Operand is MethodReference target && target.GetElementMethod() == method));

        private static bool IsDelegateStub(MethodDefinition method) =>
            method.DeclaringType.BaseType?.FullName == "System.MulticastDelegate" && method.IsRuntime;

        public object? NewObject(MethodReference ctor, GenericContext generics, object?[] args, bool cilCallSite = false)
        {
            var owner = ResolveType(ctor.DeclaringType, generics);
            if (ctor.Name != ".ctor" || !ctor.HasThis)
            {
                throw new VmFaultException($"Invalid constructor '{ctor}'.");
            }

            if (owner is ArrayType shape)
            {
                return NewRectangularArray(shape, ctor, args);
            }

            bool vararg = IsVarArg(ctor);
            var definition = FindGuestType(owner);
            ManagedBcl.RequireFinishedType(definition);
            if (vararg && (!cilCallSite || definition == null || ManagedBcl.IsFrameworkMetadata(definition)))
            {
                throw new NotSupportedException("Variable-argument calls require an interpreted CIL call site and target.");
            }
            var scope = PackageAssemblies.Scope(owner);
            var bindings = Bind(ctor, generics, owner);
            if (Bindings != null && definition != null && assemblies.IsFrameworkImage(definition.Module) &&
                Bindings.TryConstruct(definition, ctor, args, out var constructed)) return constructed;
            if (profile.Framework == null && NullableElement(owner) is not null && ctor.Parameters.Count == 1)
            {
                return Arguments(ctor, bindings, args)[0];
            }
            if (definition?.BaseType?.FullName == "System.MulticastDelegate")
            {
                InitializeModule(definition.Module);
            }
            if (profile.Framework != null && definition?.BaseType?.FullName == "System.MulticastDelegate" &&
                FindMethod(ctor, owner) is { } stub && IsDelegateStub(stub.Method) &&
                ManagedBcl.TryDelegate(this, CloseForBinding(ctor, owner, bindings), bindings, null, Arguments(ctor, bindings, args), true, out var callback))
            {
                Trace(IlExecutionKind.RuntimeBinding, stub.Method, "CLI delegate");
                return callback;
            }
            if (profile.Framework == null && !vararg && (definition == null && PackageAssemblies.IsFramework(scope) || PackageAssemblies.IsFSharp(scope) ||
                definition?.BaseType?.FullName == "System.MulticastDelegate") &&
                ManagedBcl.TryInvoke(this, CloseForBinding(ctor, owner, bindings), bindings, null, Arguments(ctor, bindings, args), true, out var value))
            {
                return value;
            }

            if (definition == null || definition.IsAbstract)
            {
                throw new VmFaultException($"Cannot construct '{owner.FullName}'.");
            }

            if (definition.IsValueType)
            {
                // A constructor can replace the entire value through its managed this pointer.
                object? instance = AllocateObject(owner, isStruct: true);
                var destination = new VmReference(() => instance, replacement => instance = replacement, owner);
                Call(ctor, generics, destination, args);
                return instance;
            }

            var obj = AllocateObject(owner, isStruct: false);
            Call(ctor, generics, obj, args);
            return obj;
        }

        private object?[] Arguments(MethodReference method, GenericContext bindings, object?[] args, int? fixedCount = null)
        {
            if (method.Parameters.Count != args.Length)
            {
                throw new VmFaultException($"Wrong argument count for '{method.FullName}'.");
            }

            int count = fixedCount ?? args.Length;
            if (count == 0)
            {
                return [];
            }

            var result = new object?[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = ConvertValue(args[i], method.Parameters[i].ParameterType, bindings);
            }

            return result;
        }

        private GenericContext Bind(MethodReference method, GenericContext caller, TypeReference owner)
        {
            var context = GenericContext.For(owner);
            if (method is not GenericInstanceMethod closed) return context;

            var arguments = new TypeReference[closed.GenericArguments.Count];
            for (int i = 0; i < arguments.Length; i++)
            {
                arguments[i] = ResolveType(closed.GenericArguments[i], caller);
            }
            return context with { Methods = arguments };
        }

        internal MethodReference CloseForBinding(MethodReference method, GenericContext caller)
        {
            var owner = ResolveType(method.DeclaringType, caller);
            return CloseForBinding(method, owner, Bind(method, caller, owner));
        }

        // A MemberRef such as List<!!0>.ToArray has two different contexts: !!0 in
        // its owner refers to the caller, whereas !0 in its result refers to List.
        private MethodReference CloseForBinding(MethodReference method, TypeReference owner, GenericContext bindings)
        {
            // SkipInit is a no-op at the destination. Its binding checks the original !!0& signature
            // because substituting T first would make an unrelated concrete by-ref signature look valid.
            if (method.Name == "SkipInit" && owner.FullName == "System.Runtime.CompilerServices.Unsafe")
            {
                return method;
            }

            if (ReferenceEquals(owner, method.DeclaringType) && !method.ContainsGenericParameter && method is not GenericInstanceMethod)
            {
                return method;
            }

            var closed = new MethodReference(method.Name, ResolveType(method.ReturnType, bindings), owner)
            {
                HasThis = method.HasThis,
                ExplicitThis = method.ExplicitThis,
                CallingConvention = method.CallingConvention
            };
            foreach (var parameter in method.Parameters)
            {
                closed.Parameters.Add(new ParameterDefinition(ResolveType(parameter.ParameterType, bindings)));
            }

            if (method is not GenericInstanceMethod generic)
            {
                return closed;
            }

            foreach (var parameter in generic.ElementMethod.GenericParameters)
            {
                closed.GenericParameters.Add(new GenericParameter(parameter.Name, closed));
            }

            var specialized = new GenericInstanceMethod(closed);
            foreach (var argument in bindings.Methods)
            {
                specialized.GenericArguments.Add(argument);
            }

            return specialized;
        }

        internal TypeReference ResultType(MethodReference method, GenericContext caller) =>
            ResolveType(method.ReturnType, method.DeclaringType is ArrayType ? caller :
                Bind(method, caller, ResolveType(method.DeclaringType, caller)));

        internal TypeReference FieldType(FieldReference field, GenericContext caller) =>
            ResolveType(field.FieldType, GenericContext.For(ResolveType(field.DeclaringType, caller)));

        internal (MethodDefinition Method, TypeReference Type)? FindMethod(MethodReference site, TypeReference owner,
            bool frameworkMetadata = false)
        {
            int fixedCount = FixedArgumentCount(site);
            if ((site is GenericInstanceMethod closed ? closed.ElementMethod : site) is MethodDefinition definition)
            {
                return (definition, owner);
            }

            if ((frameworkMetadata ? ManagedBcl.FrameworkTypeDefinition(owner) : FindGuestType(owner)) is not { } definitionOwner)
            {
                return null;
            }

            // A MemberRef names an open signature. Applying its type and method
            // arguments first can make two distinct overloads look identical.
            foreach (var (type, declaring) in Ancestors(OpenInstance(definitionOwner), frameworkOnly: frameworkMetadata))
            {
                var context = GenericContext.For(type);
                foreach (var candidate in declaring.Methods)
                {
                    if (candidate.Name == site.Name && MatchesSignature(site, GenericContext.Empty, candidate, context, fixedCount))
                    {
                        return (candidate, ResolveType(type, GenericContext.For(owner)));
                    }
                }
            }

            return null;
        }

        internal bool MatchesSignature(MethodReference first, GenericContext firstContext, MethodReference second, GenericContext secondContext,
            int? firstParameterCount = null)
        {
            first = first is GenericInstanceMethod firstInstance ? firstInstance.ElementMethod : first;
            second = second is GenericInstanceMethod secondInstance ? secondInstance.ElementMethod : second;
            int count = firstParameterCount ?? first.Parameters.Count;
            if (first.HasThis != second.HasThis || first.ExplicitThis != second.ExplicitThis ||
                first.CallingConvention != second.CallingConvention || first.GenericParameters.Count != second.GenericParameters.Count ||
                count != second.Parameters.Count ||
                TypeKey(ResolveType(first.ReturnType, firstContext)) != TypeKey(ResolveType(second.ReturnType, secondContext)))
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                if (TypeKey(ResolveType(first.Parameters[i].ParameterType, firstContext)) !=
                    TypeKey(ResolveType(second.Parameters[i].ParameterType, secondContext)))
                {
                    return false;
                }
            }

            return true;
        }

        internal void RunClassConstructor(TypeReference owner) => Initialize(owner);

        private TypeState Initialize(TypeReference owner)
        {
            var definition = FindGuestType(owner)!;
            if (!ManagedBcl.IsModuleGlobalType(definition))
            {
                InitializeModule(definition.Module);
            }
            return InitializeType(owner, definition);
        }

        private void InitializeModule(ModuleDefinition module)
        {
            var definition = module.Types[0];
            InitializeType(definition, definition);
        }

        private TypeState InitializeType(TypeReference owner, TypeDefinition definition)
        {
            var stateTable = PackageAssemblies.CustomTypeScope(owner) is { } scope
                ? scopedStatics.GetOrCreateValue(scope) : statics;
            var key = TypeKey(owner);
            if (stateTable.TryGetValue(key, out var state))
            {
                if (state.Failure != null)
                {
                    throw state.Failure;
                }

                return state;
            }
            CheckMaterializedLayout(owner);
            stateTable.Add(key, state = new TypeState());
            try
            {
                if (definition.Methods.FirstOrDefault(m => m.IsStatic && m.IsConstructor) is { } initializer)
                {
                    // A MethodDefinition's declaring type is open even when its .cctor closes over a type argument.
                    var site = new MethodReference(".cctor", initializer.ReturnType, owner) { HasThis = false };
                    using var boundary = new IlMachine.ExceptionBoundary();
                    try
                    {
                        Call(site, GenericContext.For(owner), null, [], reflectedDefinition: initializer);
                    }
                    catch (Exception cause) when (IlMachine.Catchable(cause))
                    {
                        var name = string.IsNullOrEmpty(definition.Namespace) ? definition.Name : definition.Namespace + "." + definition.Name;
                        throw new TypeInitializationException(name, cause);
                    }
                }
            }
            catch (Exception ex)
            {
                state.Failure = ex;
                throw;
            }
            return state;
        }

        internal FieldDefinition ResolveField(FieldReference field, GenericContext context) =>
            Field(field, ResolveType(field.DeclaringType, context)).Field;

        private (FieldDefinition Field, TypeReference Owner) Field(FieldReference field, TypeReference owner)
        {
            if (field is FieldDefinition exact && FindGuestType(owner) == exact.DeclaringType)
            {
                return (exact, owner);
            }

            foreach (var (type, d) in Ancestors(owner))
            {
                if (field is FieldDefinition definitionField && definitionField.DeclaringType == d)
                {
                    return (definitionField, type);
                }
                bool requireSignature = profile.Framework != null || ManagedBcl.IsModuleGlobalType(d);
                if (d.Fields.FirstOrDefault(f => f.Name == field.Name && (!requireSignature ||
                    TypeKey(ResolveType(f.FieldType, GenericContext.For(type))) == TypeKey(ResolveType(field.FieldType, GenericContext.For(owner))))) is { } definition)
                {
                    return (definition, type);
                }
            }

            throw new VmFaultException($"Missing guest field '{field.FullName}'.");
        }

        public object? ReadField(FieldReference field, GenericContext generics, object? target)
        {
            var owner = ResolveType(field.DeclaringType, generics);
            if (FindGuestType(owner) == null)
            {
                if (Bindings != null) throw new VmFaultException($"Unresolved declaring type for '{field.FullName}'.");
                object? item = null;
                if (ManagedBcl.TupleField(this, owner, field, target, false, ref item) ||
                    ManagedBcl.TryCallSiteField(this, owner, field, target, false, ref item) ||
                    ManagedBcl.TryStrongBoxField(this, owner, field, target, false, ref item) ||
                    ManagedBcl.TryGuestParameterField(this, field, target, false, ref item) ||
                    ManagedBcl.TryNullableAttributeField(field, target, out item) ||
                    ManagedBcl.InterfaceMappingField(owner, field, target, false, ref item) ||
                    ManagedBcl.LayoutAttributeField(field, target, false, ref item))
                {
                    return item;
                }

                if (PackageAssemblies.IsFramework(PackageAssemblies.Scope(owner)) &&
                                    ManagedBcl.TryGetStaticField(this, field, out var constant))
                {
                    return constant;
                }

                throw new VmFaultException($"Unsupported framework field '{field.FullName}'.");
            }
            var (member, type) = Field(field, owner);
            if (Bindings != null && assemblies.IsFrameworkImage(member.Module) &&
                Bindings.TryReadField(member, target, out var runtimeField)) return runtimeField;
            if (member.HasConstant)
            {
                return member.DeclaringType.IsEnum
                    ? ConvertValue(member.Constant, type, GenericContext.Empty) : member.Constant;
            }
            if (IsModuleRvaField(member))
            {
                return ModuleRvaReference(member, type).Value;
            }

            if (member.DeclaringType.IsEnum && member.Name == "value__")
            {
                var receiver = target is VmReference slot ? slot.Value : target;
                return ((GuestEnum)(receiver ?? throw new NullReferenceException())).Value;
            }
            if (!member.IsStatic && (target is VmReference objRef ? objRef.Value : target) is GuestObject { Bytes: { } buffer })
            {
                var fieldType = ResolveType(member.FieldType, GenericContext.For(type));
                return Decode(buffer.AsSpan(MemoryFieldOffset(type, member.Name), MemorySize(fieldType)), fieldType);
            }
            if (!member.IsStatic && (target is VmReference address ? address.Value : target) is GuestObject inline &&
                InlineShape(type) is { } shape && member == shape.Field)
            {
                return InlineStorage(inline, shape).GetValue(0);
            }
            var fields = member.IsStatic ? Initialize(type).Fields : ObjectFields(target);
            var slotField = StorageField(member);
            if (!fields.TryGetValue(slotField, out var value))
            {
                fields[slotField] = value = Default(member.FieldType, GenericContext.For(type));
            }

            return value;
        }

        public void WriteField(FieldReference field, GenericContext generics, object? target, object? value, MethodDefinition? caller = null)
        {
            value = PublishString(value);
            if (target is VmReference { IsReadOnly: true })
            {
                throw new VmFaultException("Cannot write a field through a read-only managed reference.");
            }

            var declared = ResolveType(field.DeclaringType, generics);
            if (profile.Framework == null && (ManagedBcl.TupleField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryCallSiteField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryStrongBoxField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryGuestParameterField(this, field, target, true, ref value) ||
                ManagedBcl.InterfaceMappingField(declared, field, target, true, ref value) ||
                ManagedBcl.LayoutAttributeField(field, target, true, ref value)))
            {
                return;
            }

            var (member, owner) = Field(field, declared);
            if (Bindings != null && assemblies.IsFrameworkImage(member.Module) && Bindings.TryWriteField(member, target, value))
                return;
            if (member.IsLiteral)
            {
                throw new VmFaultException($"Cannot write constant '{member.FullName}'.");
            }
            if (IsModuleRvaField(member))
            {
                var rva = ModuleRvaReference(member, owner, caller);
                rva.Value = ConvertValue(value, rva.ElementType!, GenericContext.Empty);
                return;
            }

            if (member.DeclaringType.IsEnum && member.Name == "value__")
            {
                if (target is VmReference slot)
                {
                    slot.Value = ConvertValue(value, owner, GenericContext.Empty);
                }
                else
                {
                    var box = (GuestEnum)(target ?? throw new NullReferenceException());
                    box.Value = ConvertValue(value, member.FieldType, GenericContext.Empty)!;
                }
                return;
            }
            if (!member.IsStatic && (target is VmReference objRef ? objRef.Value : target) is GuestObject { Bytes: { } buffer } bytesObject)
            {
                Encode(value, ResolveType(member.FieldType, GenericContext.For(owner))).CopyTo(buffer, MemoryFieldOffset(owner, member.Name));
                if (target is VmReference writeBack)
                {
                    writeBack.Value = bytesObject;
                }

                return;
            }
            if (!member.IsStatic && (target is VmReference address ? address.Value : target) is GuestObject inline &&
                InlineShape(owner) is { } shape && member == shape.Field)
            {
                InlineStorage(inline, shape).SetValue(ConvertValue(value, shape.Element, GenericContext.Empty), 0);
                if (target is VmReference writeBack && !ReferenceEquals(writeBack.Value, inline))
                {
                    writeBack.Value = inline;
                }

                return;
            }
            if (!member.IsStatic && target is VmReference location && location.Value is GuestObject { IsStruct: true } structure)
            {
                structure.Fields[StorageField(member)] = ConvertValue(value, member.FieldType, GenericContext.For(owner));
                if (!ReferenceEquals(location.Value, structure)) location.Value = structure;
                return;
            }
            var fields = member.IsStatic ? Initialize(owner).Fields : ObjectFields(target);
            fields[StorageField(member)] = ConvertValue(value, member.FieldType, GenericContext.For(owner));
        }

        private static Dictionary<FieldDefinition, object?> ObjectFields(object? target)
        {
            if (target is VmReference address)
            {
                target = address.Value;
            }

            if (target is null)
            {
                throw new NullReferenceException();
            }

            return target is GuestObject obj ? obj.Fields : throw new VmFaultException("Expected a guest object for a field access.");
        }

        public void Dispose()
        {
            SignalWork();
            CloseHostTasks();
            finalizerInbox?.Close();
            LoopbackTcp?.Dispose();
            continuations.Clear();
            finalizerSlots.Clear();
            Files = null;
            Domain.Slots.Clear();
            Domain.AssemblyLoadHandlers = null;
            DisposeStreamContexts();
            validation.Clear();
            ManagedBcl.ReleaseArrayPools(this);
            ReleaseMemory();
            marshaledLayouts.Clear();
            statics.Clear();
            scopedStatics.Clear();
            reflectedTypeRoots.Clear();
            ReflectedTypes.Clear();
            assemblies.Dispose();
        }
    }
}
