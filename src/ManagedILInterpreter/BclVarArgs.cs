using Mono.Cecil;

namespace ManagedILInterpreter
{
    // A numeric cookie read from guest memory cannot reconstruct the live capability.
    internal readonly record struct GuestArgumentHandle(nint Cookie, GuestArgumentList? Arguments = null);
    internal readonly record struct GuestArgumentIterator(GuestArgumentList? Arguments, int Index = 0);
    internal readonly record struct GuestVariableArgument(TypeReference Type, object? Value);

    internal sealed class GuestArgumentList(ManagedVm vm, GuestVariableArgument[] arguments)
    {
        internal sealed class Address(GuestArgumentList lifetime, Func<object?> read, Action<object?> write,
            TypeReference type, object owner, object? location, bool readOnly = false) :
            VmReference(read, write, type, owner, location, readOnly: readOnly)
        {
            public GuestArgumentList Lifetime { get; } = lifetime;
        }

        private ManagedVm? owner = vm;
        private GuestVariableArgument[]? slots = arguments;
        private readonly int thread = Environment.CurrentManagedThreadId;

        public int Count(ManagedVm accessingVm)
        {
            if (!ReferenceEquals(owner, accessingVm) || thread != Environment.CurrentManagedThreadId)
            {
                throw new NotSupportedException("The variable-argument handle is no longer active in this mod invocation.");
            }
            return slots!.Length;
        }

        public VmTypedReference Read(ManagedVm accessingVm, int index)
        {
            if (index >= Count(accessingVm))
            {
                throw new InvalidOperationException("The variable-argument iterator has no remaining arguments.");
            }

            var argument = slots![index];
            if (argument.Type is ByReferenceType byRef)
            {
                var address = argument.Value as VmReference ?? throw new NullReferenceException();
                return Alias(byRef.ElementType, address);
            }
            if (argument.Type.MetadataType == MetadataType.TypedByReference)
            {
                var typed = argument.Value as VmTypedReference ?? throw new ArgumentException("Expected an initialized TypedReference.");
                return Alias(typed.TargetType(accessingVm), typed.Address);
            }

            var type = argument.Type;
            return new VmTypedReference(new Address(this, ReadSlot, WriteSlot, type, this, index), type);

            object? ReadSlot()
            {
                Count(accessingVm);
                return slots![index].Value;
            }

            void WriteSlot(object? value)
            {
                Count(accessingVm);
                slots![index] = new GuestVariableArgument(type, accessingVm.ConvertValue(value, type, GenericContext.Empty));
            }

            VmTypedReference Alias(TypeReference element, VmReference address)
            {
                return new VmTypedReference(new Address(this, ReadAlias, WriteAlias, element, address.Owner ?? address,
                    address.Location, address.IsReadOnly), element);

                object? ReadAlias()
                {
                    Count(accessingVm);
                    return address.Value;
                }

                void WriteAlias(object? value)
                {
                    Count(accessingVm);
                    address.Value = value;
                }
            }
        }

        public void Close()
        {
            owner = null;
            slots = null;
        }
    }

    internal partial class ManagedVm
    {
        // ECMA-335 calling-convention flags occupy the upper nibble.
        internal static bool IsVarArg(MethodReference method) =>
            ((int)method.CallingConvention & 0x0f) == (int)MethodCallingConvention.VarArg;

        private static int FixedArgumentCount(MethodReference method)
        {
            int fixedCount = method.Parameters.Count;
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                if (method.Parameters[i].ParameterType is not SentinelType)
                {
                    continue;
                }
                if (!IsVarArg(method) || method is MethodDefinition || fixedCount != method.Parameters.Count)
                {
                    throw new VmFaultException($"Invalid variable-argument sentinel in '{method.FullName}'.");
                }
                fixedCount = i;
            }
            return fixedCount;
        }

        private GuestVariableArgument[] VariableArguments(MethodReference site, GenericContext caller, object?[] args, int first)
        {
            var optional = new GuestVariableArgument[args.Length - first];
            for (int i = first; i < args.Length; i++)
            {
                Tick();
                var parameter = site.Parameters[i].ParameterType;
                var type = ResolveType(parameter is SentinelType sentinel ? sentinel.ElementType : parameter, caller);
                var element = type is ByReferenceType byRef ? byRef.ElementType : type;
                if (element.MetadataType == MetadataType.Void || element is GenericParameter ||
                    type.MetadataType != MetadataType.TypedByReference && ManagedBcl.IsByRefLike(this, element))
                {
                    throw new NotSupportedException($"Variable argument type '{type.FullName}' cannot be enumerated.");
                }
                optional[i - first] = new GuestVariableArgument(type, ConvertValue(args[i], type, GenericContext.Empty));
            }
            return optional;
        }
    }

    internal static partial class ManagedBcl
    {
        internal static bool IsArgumentHandle(TypeReference type) => type is not TypeSpecification &&
            type.FullName == "System.RuntimeArgumentHandle" && ScalarPlatformType(type);

        internal static bool IsArgumentIterator(TypeReference type) => type is not TypeSpecification &&
            type.FullName == "System.ArgIterator" && ScalarPlatformType(type);

        internal static bool IsArgumentListType(TypeReference type) => IsArgumentHandle(type) || IsArgumentIterator(type);

        private static bool TryArgumentIterator(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            if (!IsArgumentIterator(method.DeclaringType) || !method.HasThis || !ValidScalarSignature(method))
            {
                return false;
            }

            var receiver = target as VmReference;
            switch (method.FullName)
            {
                case "System.Void System.ArgIterator::.ctor(System.RuntimeArgumentHandle)":
                case "System.Void System.ArgIterator::.ctor(System.RuntimeArgumentHandle,System.Void*)":
                    if (args[0] is not GuestArgumentHandle handle)
                    {
                        throw new InvalidCastException("Expected a guest argument handle.");
                    }
                    if (handle.Cookie == 0)
                    {
                        throw new ArgumentException("The argument handle is uninitialized.", "arglist");
                    }
                    if (handle.Arguments == null)
                    {
                        throw new NotSupportedException("The variable-argument handle was not issued by this mod invocation.");
                    }
                    handle.Arguments.Count(vm);
                    if (args.Length != 1)
                    {
                        throw new NotSupportedException("A pointer cannot initialize a managed variable-argument iterator.");
                    }
                    var initialized = new GuestArgumentIterator(handle.Arguments);
                    if (construct)
                    {
                        result = initialized;
                    }
                    else
                    {
                        (receiver ?? throw new InvalidCastException("Expected an argument iterator address.")).Value = initialized;
                    }
                    return true;
                case "System.Void System.ArgIterator::End()": return true;
                case "System.Int32 System.ArgIterator::GetRemainingCount()":
                case "System.TypedReference System.ArgIterator::GetNextArg()":
                case "System.TypedReference System.ArgIterator::GetNextArg(System.RuntimeTypeHandle)":
                case "System.RuntimeTypeHandle System.ArgIterator::GetNextArgType()":
                    if (receiver?.Value is not GuestArgumentIterator iterator || iterator.Arguments == null)
                    {
                        if (args.Length != 0)
                        {
                            throw new ArgumentNullException(null, "The argument iterator is uninitialized.");
                        }
                        throw new NotSupportedException("The argument iterator is uninitialized.");
                    }
                    if (method.Name == "GetRemainingCount")
                    {
                        result = iterator.Arguments.Count(vm) - iterator.Index;
                        return true;
                    }
                    var argument = iterator.Arguments.Read(vm, iterator.Index);
                    if (method.Name == "GetNextArgType")
                    {
                        result = new VmTypeHandle(argument.Element);
                        return true;
                    }
                    // For a managed list both GetNextArg overloads use the call-site signature.
                    receiver.Value = iterator with { Index = iterator.Index + 1 };
                    result = argument;
                    return true;
                default: return false;
            }
        }
    }
}
