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

        private readonly PackageAssemblies assemblies = new(hostContract);
        internal PackageAssemblies Assemblies => assemblies;
        internal AssemblyDefinition? EntryAssembly { get; private set; }
        internal RuntimeProfile Profile => profile;
        private readonly Dictionary<string, TypeState> statics = new(StringComparer.Ordinal);
        private readonly PortableResettableWeakTable<PackageAssemblies, Dictionary<string, TypeState>> scopedStatics = new();
        private readonly ConditionalWeakTable<Array, TypeReference> arrayTypes = new();
        internal readonly Dictionary<string, WeakReference<ManagedBcl.BclType>> ReflectedTypes = new(StringComparer.Ordinal);
        private readonly AssemblyTypeCache<string, ManagedBcl.BclType> reflectedTypeRoots = new();
        private int depth;
        private long instructions;
        internal long InstructionCount => instructions;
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
            // A class library selected by the host has no CLI process entry point.
            EntryAssembly = assembly.EntryPoint != null ? assembly : null;
            return assembly;
        }

        internal object? Boundary(object? value) => value is null or string or bool or sbyte or byte or short
            or ushort or int or uint or long or ulong or float or double ? PublishString(value) :
            throw new InvalidCastException($"A mod cannot pass '{value.GetType().Name}' across the game boundary.");

        private const int BudgetCheckMask = 255;

        [MethodImplAttribute(MethodImplOptions.AggressiveInlining)]
        public void Tick()
        {
            if (++instructions > limits.MaximumInstructions || (instructions & BudgetCheckMask) == 0)
                CheckBudget();
        }

        [MethodImplAttribute(MethodImplOptions.NoInlining)]
        private void CheckBudget()
        {
            if (instructions > limits.MaximumInstructions)
            {
                throw new VmLimitException($"Managed mod '{Name}' exceeded its execution budget of {limits.MaximumInstructions} instructions.");
            }

            if (PortableHostCollections.GetElapsedTime(started) > limits.MaximumDuration)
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
            bool virtualCall = false, TypeReference? constrained = null, MethodDefinition? reflectedDefinition = null,
            bool ownsArguments = false)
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
                    var result = DispatchCall(method, generics, target, args, virtualCall, constrained, reflectedDefinition, ownsArguments);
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
                    ownsArguments = false;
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
            bool virtualCall, TypeReference? constrained, MethodDefinition? reflectedDefinition, bool ownsArguments)
        {
            Tick();
            if (method is MethodDefinition direct && !virtualCall && constrained == null && reflectedDefinition == null &&
                directCalls.TryGetValue(direct, out var cache) && (direct.IsStatic || target is VmReference))
            {
                // Only closed MethodDefs from immutable guest modules are cached.
                // Preserve argument conversion, type initialization, limits and tail transfers.
                var converted = Arguments(direct, GenericContext.Empty, args, reuse: ownsArguments);
                if (!direct.IsStatic && ((VmReference)target!).Value == null)
                    throw new NullReferenceException();
                if (direct.IsStatic || direct.IsConstructor) Initialize(direct.DeclaringType);
                else InitializeModule(direct.Module);
                return ExecuteBody(direct, GenericContext.Empty, target, converted, null, cache);
            }
            if (ManagedBcl.IsMalformedInvocationListFactory(method))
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
            if (PackageAssemblies.IsFramework(PackageAssemblies.Scope(owner)))
            {
                if (ManagedBcl.IsSpanCast(method))
                {
                    return ManagedBcl.CastSpan(this, method, bindings, values);
                }
                if (ManagedBcl.IsSpanReference(method))
                {
                    return ManagedBcl.SpanReference(this, method, bindings, values);
                }
                if (ManagedBcl.IsListMarshal(method))
                    return ManagedBcl.ListMarshal(this, method, bindings, values);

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
            if (method.Name == ".ctor" && target is VmReference nativeSlot &&
                owner.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr &&
                ManagedBcl.TryNativeInteger(method, null, values, out var initializedInteger))
            {
                nativeSlot.Value = initializedInteger;
                return null;
            }
            if (NullableElement(owner) is { } underlying)
            {
                return CallNullable(method, underlying, target, values);
            }
            if (constrained is not null && NullableElement(ResolveType(constrained, generics)) is { } constrainedElement &&
                owner.MetadataType == MetadataType.Object && method.Name is "ToString" or "GetHashCode" or "Equals")
            {
                return CallNullable(method, constrainedElement, target, values);
            }
            var receiver = target is VmReference reference ? reference.Value : target;
            if (constrained != null && receiver is int number && method.Name == "ToString" && values.Length == 0 &&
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
                if (ManagedBcl.IsFrameworkMetadata(exact.Value.Method.DeclaringType) && FindGuestType(runtime) == null &&
                    ManagedBcl.TryFrameworkStaticInterface(this, runtime, CloseForBinding(method, owner, bindings), values, out var scalarResult))
                {
                    return scalarResult;
                }
            }
            else if (virtualCall && receiver is GuestObject instance)
            {
                exact = ResolveVirtualMethod(method, owner, instance.Type, exact);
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
            if (exact is { } factory && IsObjectArrayDelegateFactory(factory.Method))
            {
                return ManagedBcl.CreateObjectArrayDelegate(this, factory.Method, values);
            }
            if (!vararg && (exact == null && PackageAssemblies.IsFramework(scope) || PackageAssemblies.IsFSharp(scope)
                || exact is { } implementation && IsDelegateStub(implementation.Method))
                && ManagedBcl.TryInvoke(this, CloseForBinding(method, owner, bindings), bindings,
                    method.Name == ".ctor" || receiver is ManagedBcl.GuestTuple && method.Name is "GetHashCode" or "ToString" ||
                    owner.FullName is ManagedBcl.InterpolationHandlerName or ManagedBcl.BuilderHandlerName ||
                    ManagedBcl.IsDictionaryEntry(owner) ||
                    ManagedBcl.IsInvocationListEnumerator(owner) || ManagedBcl.IsArgumentIterator(owner)
                        ? target : receiver, values, false, out var result))
            {
                if (!virtualCall && constrained == null && reflectedDefinition == null && exact == null &&
                    declared == null && ReferenceEquals(owner, method.DeclaringType))
                    RememberScalarSite(method);
                return result;
            }

            if (frameworkTarget is { } platformMethod &&
                TryInvokeFrameworkInterfaceTarget(platformMethod.Method, platformMethod.Type, bindings.Methods, receiver, values, out result))
            {
                return result;
            }

            if (frameworkTarget is { } platformDefault && ManagedBcl.FrameworkForwardedCall(platformDefault.Method,
                GenericContext.For(platformDefault.Type) with { Methods = bindings.Methods }) is { } forwarded)
            {
                return Call(forwarded.Site, GenericContext.Empty, null, values, false, constrained: forwarded.Constraint);
            }
            if (frameworkTarget is { } utf8Default &&
                (ManagedBcl.TryFrameworkUtf8ParseDefault(this, utf8Default.Method, utf8Default.Type, values, out result) ||
                 ManagedBcl.TryFrameworkUtf8FormatDefault(this, utf8Default.Method, receiver, constrained != null, values, out result)))
            {
                return result;
            }

            if (exact is not { } selected)
            {
                throw new VmFaultException($"Unsupported mod call '{method.FullName}'.");
            }

            var def = selected.Method;
            if (receiver != null && IsVirtualPythonTerminalProbe(def)) return false;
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
            if (assemblies.IsStreamModule(def.Module) && !validation.GetValue(def, static _ => new()).Reachable)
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

            if (def.IsStatic && def.Name != ".cctor" || def.IsConstructor && !def.IsStatic)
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

            if (def.DeclaringType.IsValueType && !def.IsStatic && target is not VmReference)
            {
                target = ReceiverSlot(receiver);
            }
            else if (!def.DeclaringType.IsValueType)
            {
                // A constrained value-type call with no struct implementation invokes the
                // interface default on a box. An interface call on an existing box reuses it.
                target = constrained != null && def.DeclaringType.IsInterface && receiver is GuestObject { IsStruct: true }
                    ? Copy(receiver) : receiver;
            }

            if (!runtimeAsync)
            {
                ValidateMethodBody(def);
            }
            var optional = vararg ? VariableArguments(method, generics, args, fixedCount) : null;
            if (def.Name is "GetExtensionOperator" or "GetOperatorMapping" or "GetExtensionMembers" &&
                TryOperatorLookup(def, receiver, values, out var lookup)) return lookup;
            if (method == def && !virtualCall && constrained == null && reflectedDefinition == null &&
                !vararg && !runtimeAsync && GetType() == typeof(ManagedVm) && assemblies.IsFixedImage(def.Module) &&
                !def.HasGenericParameters && !def.DeclaringType.HasGenericParameters && !def.DeclaringType.IsExplicitLayout &&
                (def.IsStatic && def.Name != ".cctor" || def.DeclaringType.IsValueType) &&
                def.Name is not ("GetExtensionOperator" or "GetOperatorMapping" or "GetExtensionMembers") &&
                !PackageAssemblies.IsFramework(def.Module.Assembly.Name) && !directCalls.ContainsKey(def))
                directCalls.Add(def, directCalls.Count < 512 ? IlMachine.FrameCache.Create(this, def) : null);
            return ExecuteBody(def, frame, target, values, optional);
        }

        // Keep the closure off the common path where a managed address already exists.
        private static VmReference ReceiverSlot(object? receiver) => new(() => receiver, v => receiver = v);

        private readonly Dictionary<MethodDefinition, IlMachine.FrameCache?> directCalls = [];

        internal bool IsDirectFieldRead(MethodDefinition method) =>
            directCalls.TryGetValue(method, out var cache) && cache is { ReadsFieldOnly: true };

        internal bool HasCachedBody(MethodDefinition method) =>
            directCalls.TryGetValue(method, out var cache) && cache != null;

        internal bool TryStackCall(MethodDefinition method, EvaluationStack stack, out object? result, out bool pushed)
        {
            result = null;
            pushed = false;
            if (!directCalls.TryGetValue(method, out var cache) || cache is not { CanTakeStack: true } ||
                depth >= limits.MaximumCallDepth || stack.Count < method.Parameters.Count ||
                !initializedTypes.ContainsKey(method.DeclaringType)) return false;
            CheckHostStack();
            depth++;
            try
            {
                Tick();
                result = cache.ExecuteStack(this, stack, out pushed);
                return true;
            }
            finally { depth--; }
        }

        // Only fixed, validated bodies with no calls, locals or exceptional
        // operations qualify. Leave every possible budget failure to the real
        // frame so that the failing instruction and its guest trace are exact.
        internal bool TryScalarAccess(MethodDefinition method, object? input, bool construct, EvaluationStack stack)
        {
            if (!directCalls.TryGetValue(method, out var cache) || cache?.ScalarField is not { } field ||
                method.IsConstructor != construct ||
                !initializedTypes.ContainsKey(method.DeclaringType)) return false;

            // After ldarga/ldloca: call, dispatch, ldarg.0, ldfld, ret.
            // After newobj: dispatch, ldarg.0, ldarg.1, stfld, ret.
            const int cost = 5;
            if (!CanFuseCall(cost)) return false;
            WideValue word;
            if (construct)
            {
                if (stack.Count == 0 || !stack.TryNumber(0, cache.ScalarKind, out word)) return false;
            }
            else if (input is GuestObject.ScalarValue snapshot && snapshot.Field == field)
                word = snapshot.Word;
            else if (input is not GuestObject { IsStruct: true } item || item.Type != method.DeclaringType ||
                !item.TryReadScalar(field, cache.ScalarKind, out word)) return false;

            instructions += cost;
            if (construct)
            {
                stack.Drop();
                stack.Push(new GuestObject.ScalarValue(field, cache.ScalarKind, word));
            }
            else stack.PushNumber(word, cache.ScalarKind);
            return true;
        }

        private readonly Dictionary<MethodReference, string> scalarSignatures = [];

        // Cecil formats a method signature on every FullName read. Generated
        // bindings still validate the signature before selecting an overload.
        internal string ScalarSignature(MethodReference method)
        {
            if (scalarSignatures.TryGetValue(method, out var signature)) return signature;
            signature = method.FullName;
            if (scalarSignatures.Count < 1024 && method.MetadataToken is { TokenType: TokenType.MemberRef, RID: > 0 } &&
                assemblies.IsFixedImage(method.Module))
                scalarSignatures.Add(method, signature);
            return signature;
        }

        private object? ExecuteBody(MethodDefinition def, GenericContext frame, object? target, object?[] values,
            GuestVariableArgument[]? optional, IlMachine.FrameCache? cache = null)
        {
            if (def.IsStatic && def.ReturnType.MetadataType == MetadataType.Int32 && TryRunInt32(def, values, out var integer))
                return ConvertValue(integer, def.ReturnType, frame);
            var outcome = IlMachine.Execute(this, def, frame, target, values, optional, cache);
            // Cached synchronous bodies can only complete via ret, which has
            // already converted and copied the returned value for the caller.
            return cache != null || outcome is TailTransfer ? outcome : ConvertValue(outcome, def.ReturnType, frame);
        }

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
            if (NullableElement(owner) is not null && ctor.Parameters.Count == 1)
            {
                return Arguments(ctor, bindings, args)[0];
            }
            if (definition?.BaseType?.FullName == "System.MulticastDelegate")
            {
                InitializeModule(definition.Module);
            }
            if (!vararg && (definition == null && PackageAssemblies.IsFramework(scope) || PackageAssemblies.IsFSharp(scope) ||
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

        private object?[] Arguments(MethodReference method, GenericContext bindings, object?[] args,
            int? fixedCount = null, bool reuse = false)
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

            var result = reuse ? args : new object?[count];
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
            var types = new TypeReference[closed.GenericArguments.Count];
            for (int i = 0; i < types.Length; i++)
                types[i] = ResolveType(closed.GenericArguments[i], caller);
            return context with { Methods = types };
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
            ResolveType(method.ReturnType, method.ReturnType is not (TypeSpecification or GenericParameter) ||
                method.DeclaringType is ArrayType ? caller : Bind(method, caller, ResolveType(method.DeclaringType, caller)));

        internal TypeReference FieldType(FieldReference field, GenericContext caller) =>
            ResolveType(field.FieldType, field.FieldType is TypeSpecification or GenericParameter
                ? GenericContext.For(ResolveType(field.DeclaringType, caller)) : caller);

        // Only cache successful lookups of immutable MemberRefs. The open declaring type
        // is still substituted on every use, including inherited methods on generic bases.
        private readonly Dictionary<(MethodReference Site, TypeDefinition Owner),
            (MethodDefinition Method, TypeReference OpenType)> memberRefs = [];

        private (MethodDefinition Method, TypeReference Type)? FindMethod(MethodReference site, TypeReference owner,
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

            bool cacheable = !frameworkMetadata && site.MetadataToken is { TokenType: TokenType.MemberRef, RID: > 0 } &&
                assemblies.IsFixedImage(site.Module) && assemblies.IsFixedImage(definitionOwner.Module);
            if (cacheable && memberRefs.TryGetValue((site, definitionOwner), out var cached))
                return (cached.Method, ResolveType(cached.OpenType, GenericContext.For(owner)));

            // A MemberRef names an open signature. Applying its type and method
            // arguments first can make two distinct overloads look identical.
            foreach (var (type, declaring) in Ancestors(OpenInstance(definitionOwner), frameworkOnly: frameworkMetadata))
            {
                var context = GenericContext.For(type);
                foreach (var candidate in declaring.Methods)
                {
                    if (candidate.Name == site.Name && MatchesSignature(site, GenericContext.Empty, candidate, context, fixedCount))
                    {
                        var resolved = ResolveType(type, GenericContext.For(owner));
                        if (cacheable && memberRefs.Count < 4096 && assemblies.IsFixedImage(candidate.Module))
                            memberRefs[(site, definitionOwner)] = (candidate, type);
                        return (candidate, resolved);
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

        private readonly Dictionary<TypeDefinition, TypeState> initializedTypes = [];
        private readonly HashSet<ModuleDefinition> initializedModules = [];

        private TypeState Initialize(TypeReference owner)
        {
            if (owner is TypeDefinition exact && initializedTypes.TryGetValue(exact, out var ready)) return ready;
            var definition = FindGuestType(owner)!;
            if (!ManagedBcl.IsModuleGlobalType(definition))
            {
                InitializeModule(definition.Module);
            }
            return InitializeType(owner, definition);
        }

        private void InitializeModule(ModuleDefinition module)
        {
            if (initializedModules.Contains(module)) return;
            var definition = module.Types[0];
            InitializeType(definition, definition);
        }

        private TypeState InitializeType(TypeReference owner, TypeDefinition definition)
        {
            var stateTable = PackageAssemblies.CustomTypeScope(owner) is { } scope
                ? scopedStatics.GetValue(scope, static _ => new()) : statics;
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
            // Never publish a partially initialized state during recursive .cctor calls.
            if (owner == definition && !definition.HasGenericParameters && assemblies.IsFixedImage(definition.Module))
            {
                if (ManagedBcl.IsModuleGlobalType(definition)) initializedModules.Add(definition.Module);
                if (initializedModules.Contains(definition.Module)) initializedTypes[definition] = state;
            }
            return state;
        }

        private readonly Dictionary<(FieldReference Site, TypeDefinition Owner, TypeDefinition Argument),
            FieldDefinition> genericFields = [];

        private (FieldDefinition Field, TypeReference Owner) Field(FieldReference field, TypeReference owner)
        {
            if (field is FieldDefinition exact && FindGuestType(owner) == exact.DeclaringType)
            {
                return (exact, owner);
            }

            // Generic IL often names even its own fields via MemberRef. Cache only a
            // verified direct match, keyed by the actual closed type (never just T).
            if (owner is GenericInstanceType { ElementType: TypeDefinition definition, GenericArguments: [TypeDefinition argument] } &&
                field.MetadataToken is { TokenType: TokenType.MemberRef, RID: > 0 } &&
                assemblies.IsFixedImage(field.Module) && assemblies.IsFixedImage(definition.Module) &&
                assemblies.IsFixedImage(argument.Module))
            {
                var key = (field, definition, argument);
                if (genericFields.TryGetValue(key, out var cached)) return (cached, owner);
                var resolved = FindField(field, owner);
                if (ReferenceEquals(resolved.Owner, owner) && genericFields.Count < 4096)
                    genericFields[key] = resolved.Field;
                return resolved;
            }
            return FindField(field, owner);
        }

        private (FieldDefinition Field, TypeReference Owner) FindField(FieldReference field, TypeReference owner)
        {
            foreach (var (type, d) in Ancestors(owner))
            {
                if (field is FieldDefinition definitionField && definitionField.DeclaringType == d)
                {
                    return (definitionField, type);
                }
                bool global = ManagedBcl.IsModuleGlobalType(d);
                if (d.Fields.FirstOrDefault(f => f.Name == field.Name && (!global ||
                    TypeKey(ResolveType(f.FieldType, GenericContext.Empty)) == TypeKey(ResolveType(field.FieldType, GenericContext.Empty)))) is { } definition)
                {
                    return (definition, type);
                }
            }

            throw new VmFaultException($"Missing guest field '{field.FullName}'.");
        }

        // Cache only the metadata of closed FieldDefs, never a receiver or a
        // value. A missing entry still needs initialization and default storage.
        private readonly Dictionary<FieldDefinition, TypeReference?> directFields = [];

        internal bool TryDirectField(FieldDefinition field, object? target, bool write,
            ref object? value, out TypeReference? type)
        {
            var owner = field.DeclaringType;
            if (!directFields.TryGetValue(field, out type))
            {
                if (directFields.Count >= 2048 || !assemblies.IsFixedImage(owner.Module)) return false;
                if (!owner.HasGenericParameters && !owner.IsExplicitLayout && !owner.IsEnum &&
                    (field.IsStatic || !owner.IsValueType) && !field.IsLiteral && !field.HasConstant &&
                    field.RVA == 0 && !field.FieldType.ContainsGenericParameter &&
                    !PackageAssemblies.IsFramework(owner.Module.Assembly.Name) && FindGuestType(owner) == owner)
                    type = ResolveType(field.FieldType, GenericContext.Empty);
                directFields.Add(field, type);
            }
            if (type == null) return false;
            if (field.IsStatic)
                return !write && target == null && initializedTypes.TryGetValue(owner, out var state) &&
                    state.Fields.TryGetValue(field, out value);

            if (target is not GuestObject { IsStruct: false, Bytes: null } instance || instance.Type != owner)
                return false;
            if (!write) return instance.Fields.TryGetValue(field, out value);
            instance.Fields[field] = ConvertValue(PublishString(value), type, GenericContext.Empty);
            return true;
        }

        public object? ReadField(FieldReference field, GenericContext generics, object? target)
        {
            var owner = ResolveType(field.DeclaringType, generics);
            if (FindGuestType(owner) == null)
            {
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
            if (!member.IsStatic && (target is VmReference objRef ? objRef.Value : target) is GuestObject instance)
            {
                if (instance.Bytes is { } buffer)
                {
                    var fieldType = ResolveType(member.FieldType, GenericContext.For(type));
                    return Decode(buffer.AsSpan(MemoryFieldOffset(type, member.Name), MemorySize(fieldType)), fieldType);
                }
                if (instance.TryReadSingle(member, out var stored)) return stored;
                if (InlineShape(type) is { } shape && member == shape.Field)
                    return InlineStorage(instance, shape).GetValue(0);
                target = instance;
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
            if (ManagedBcl.TupleField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryCallSiteField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryStrongBoxField(this, declared, field, target, true, ref value) ||
                ManagedBcl.TryGuestParameterField(this, field, target, true, ref value) ||
                ManagedBcl.InterfaceMappingField(declared, field, target, true, ref value) ||
                ManagedBcl.LayoutAttributeField(field, target, true, ref value))
            {
                return;
            }

            var (member, owner) = Field(field, declared);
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
                structure.WriteStructField(StorageField(member), ConvertValue(value, member.FieldType, GenericContext.For(owner)));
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
            memberRefs.Clear();
            genericFields.Clear();
            directFields.Clear();
            fixedDispatch.Clear();
            ManagedBcl.ReleaseArrayPools(this);
            ReleaseMemory();
            marshaledLayouts.Clear();
            statics.Clear();
            initializedModules.Clear();
            initializedTypes.Clear();
            directCalls.Clear();
            scalarSignatures.Clear();
            wideOperators.Clear();
            scalarSites.Clear();
            scopedStatics.Clear();
            reflectedTypeRoots.Clear();
            ReflectedTypes.Clear();
            assemblies.Dispose();
        }
    }
}
