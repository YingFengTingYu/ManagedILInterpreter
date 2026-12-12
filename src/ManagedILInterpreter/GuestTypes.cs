#if MANAGEDIL_PORTABLE_WIDE_STORAGE && !NETSTANDARD2_0
using Half = ManagedILInterpreter.PortableHalf;
using Int128 = ManagedILInterpreter.PortableInt128;
using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mono.Cecil;
using ParameterModifier = System.Reflection.ParameterModifier;

namespace ManagedILInterpreter
{
    internal sealed class VmFaultException(string message, Exception? inner = null) : Exception(message, inner);
    internal sealed class VmLimitException(string message) : Exception(message);
    internal sealed class GuestException(object value) : Exception(value is GuestObject guest ? guest.BaseExceptionMessage : value.ToString())
    {
        public object Value { get; } = value;
    }

    internal class VmReference(Func<object?> read, Action<object?> write, TypeReference? elementType = null,
        object? owner = null, object? location = null, Func<VmPointer>? pointer = null, bool readOnly = false,
        Func<object?>? readNullablePayload = null)
    {
        public object? Value { get => read(); set => write(value); }
        public TypeReference? ElementType { get; } = elementType;
        internal object? Owner => owner;
        internal object? Location => location;
        internal VmPointer? Pointer => pointer?.Invoke();
        internal bool IsReadOnly => readOnly;
        internal object? ReadNullablePayload() => readNullablePayload?.Invoke();
        public bool SameLocation(VmReference other) => ReferenceEquals(this, other) ||
            owner != null && Equals(location, other.Location) && (ReferenceEquals(owner, other.Owner) ||
                owner is VmReference left && other.Owner is VmReference right && left.SameLocation(right) ||
                owner is VmInlineBuffer a && other.Owner is VmInlineBuffer b && a.Source.SameLocation(b.Source));
        public VmReference Typed(TypeReference type) => ElementType == null
            ? new(read, write, type, owner ?? this, location, pointer, readOnly, readNullablePayload) : this;
    }

    internal sealed record GuestExceptionState(string? Message, object? Inner, string? Source = null, string? HelpLink = null);

    internal class GuestObject(TypeReference type, bool isStruct)
    {
        // Most guest values only need a type and a field. Keep exceptional,
        // framework-backed and explicitly laid out storage off that hot path.
        private sealed class Extra
        {
            internal GuestExceptionState? Exception;
            internal int HResult;
            internal object? FrameworkBase;
            internal byte[]? Bytes;
            internal Array? Inline;
        }
        private Extra? extra;
        private Extra Data => extra ??= new();
        public GuestExceptionState? ExceptionState
        {
            get => extra?.Exception;
            set { if (value != null || extra != null) Data.Exception = value; }
        }
        internal string BaseExceptionMessage => ExceptionState?.Message ?? $"Exception of type '{Type.FullName.Replace('/', '+')}' was thrown.";
        internal int ExceptionHResult
        {
            get => extra?.HResult ?? 0;
            set { if (value != 0 || extra != null) Data.HResult = value; }
        }
        public TypeReference Type { get; } = type;
        public bool IsStruct { get; } = isStruct;
        internal object? FrameworkBase
        {
            get => extra?.FrameworkBase;
            set { if (value != null || extra != null) Data.FrameworkBase = value; }
        }
        public byte[]? Bytes
        {
            get => extra?.Bytes;
            set { if (value != null || extra != null) Data.Bytes = value; }
        }
        internal Array? InlineElements
        {
            get => extra?.Inline;
            set { if (value != null || extra != null) Data.Inline = value; }
        }
        // A small value type is copied frequently. Keep the first write inline until
        // a second field or an API requiring the complete map is used.
        private object? fieldStorage; // null, the first FieldDefinition, or a full field map
        private object? firstValue;
        // A box exposed to the guest can be mutated by unbox. Only share this
        // private immutable value, and materialize a fresh box at each exit.
        internal sealed class ScalarValue(FieldDefinition definition, WideKind kind, WideValue word)
        {
            internal FieldDefinition Field => definition;
            internal WideValue Word => word;
            internal object Box() => word.Box(kind);
        }
        internal GuestObject(ScalarValue snapshot) : this(snapshot.Field.DeclaringType, true)
        {
            fieldStorage = snapshot.Field;
            firstValue = snapshot;
        }
        internal ScalarValue? Snapshot => extra == null && firstValue is ScalarValue value &&
            ReferenceEquals(fieldStorage, value.Field) ? value : null;
        private object? ReadSingle() => firstValue is ScalarValue scalar ? scalar.Box() : firstValue;
        internal bool TryReadScalar(FieldDefinition field, WideKind kind, out WideValue word)
        {
            word = default;
            if (fieldStorage != field) return false;
            if (firstValue is not ScalarValue scalar) return WideValue.TryRead(firstValue, kind, out word);
            word = scalar.Word;
            return true;
        }
        internal bool HasSingleScalar => extra == null && fieldStorage is FieldDefinition &&
            firstValue is int or long or float or double or Int128 or UInt128 or ScalarValue;

        public Dictionary<FieldDefinition, object?> Fields
        {
            get
            {
                if (fieldStorage is Dictionary<FieldDefinition, object?> map) return map;
                var fields = new Dictionary<FieldDefinition, object?>();
                if (fieldStorage is FieldDefinition first) fields.Add(first, ReadSingle());
                fieldStorage = fields;
                firstValue = null;
                return fields;
            }
        }

        internal bool TryReadSingle(FieldDefinition field, out object? value)
        {
            bool found = ReferenceEquals(field, fieldStorage);
            value = found ? ReadSingle() : null;
            return found;
        }

        internal void WriteStructField(FieldDefinition field, object? value)
        {
            if (fieldStorage == null || ReferenceEquals(fieldStorage, field))
            {
                fieldStorage = field;
                firstValue = value;
            }
            else Fields[field] = value;
        }

        internal bool TryCopySingle(ManagedVm vm, GuestObject destination)
        {
            if (fieldStorage is Dictionary<FieldDefinition, object?> || Bytes != null || InlineElements != null) return false;
            if (fieldStorage is FieldDefinition first)
            {
                if (firstValue is ScalarValue)
                {
                    destination.WriteStructField(first, firstValue);
                    return true;
                }
                var type = vm.ResolveType(first.FieldType, GenericContext.For(Type));
                destination.WriteStructField(first, type.IsValueType ? vm.Copy(firstValue) : firstValue);
            }
            return true;
        }
        public override string ToString() => Type.FullName;
    }

    internal readonly record struct GenericContext(IReadOnlyList<TypeReference> Types, IReadOnlyList<TypeReference> Methods,
        bool RequireArguments = false)
    {
        public static GenericContext Empty => new([], []);

        public static GenericContext For(TypeReference type) => new(
            type is GenericInstanceType closed ? closed.GenericArguments.ToArray() : Array.Empty<TypeReference>(), []);
    }

    internal partial class ManagedVm
    {
        public TypeDefinition? FindGuestType(TypeReference type)
        {
            var definition = assemblies.Find(type);
            if (definition?.IsExplicitLayout == true)
            {
                _ = ValueSlots(type, definition);
            }

            return definition;
        }

        public TypeReference ResolveType(TypeReference type, GenericContext generics)
        {
            // TypeReferences are metadata only. No guest type is materialized as a CLR Type.
            switch (type)
            {
                case GenericParameter parameter:
                    var args = parameter.Type == GenericParameterType.Type ? generics.Types : generics.Methods;
                    if ((uint)parameter.Position < (uint)args.Count && args[parameter.Position] is { } argument)
                    {
                        return argument;
                    }
                    if (generics.RequireArguments)
                    {
                        throw new BadImageFormatException($"Missing generic argument for '{parameter}'.");
                    }

                    return type;
                case GenericInstanceType closed:
                    var result = new GenericInstanceType(assemblies.Canonical(closed.ElementType));
                    foreach (var arg in closed.GenericArguments)
                    {
                        result.GenericArguments.Add(ResolveType(arg, generics));
                    }

                    return result;
                case ArrayType array:
                    var resolvedArray = new ArrayType(ResolveType(array.ElementType, generics), array.Rank);
                    if (!array.IsVector)
                    {
                        for (int i = 0; i < array.Rank; i++)
                        {
                            resolvedArray.Dimensions[i] = array.Dimensions[i];
                        }
                    }
                    return resolvedArray;
                case ByReferenceType address:
                    return new ByReferenceType(ResolveType(address.ElementType, generics));
                case PointerType pointerType:
                    return new PointerType(ResolveType(pointerType.ElementType, generics));
                case PinnedType pinned:
                    return ResolveType(pinned.ElementType, generics);
                case FunctionPointerType pointer:
                    var signature = new FunctionPointerType
                    {
                        ReturnType = ResolveType(pointer.ReturnType, generics),
                        HasThis = pointer.HasThis,
                        ExplicitThis = pointer.ExplicitThis,
                        CallingConvention = pointer.CallingConvention
                    };
                    foreach (var parameter in pointer.Parameters)
                    {
                        signature.Parameters.Add(new ParameterDefinition(ResolveType(parameter.ParameterType, generics)));
                    }
                    return signature;
                case RequiredModifierType required:
                    return ResolveType(required.ElementType, generics);
                case OptionalModifierType optional:
                    return ResolveType(optional.ElementType, generics);
                default:
                    var canonical = assemblies.Canonical(type);
                    return canonical.FullName == ManagedBcl.BigIntegerName ? assemblies.CanonicalBigInteger(canonical) :
                        ManagedBcl.CanonicalBoundValue(canonical);
            }
        }

        private sealed record NamedTypeKey(string Scope, string Name, string Value);
        private static readonly PortableResettableWeakTable<TypeReference, NamedTypeKey> namedTypeKeys = new();

        internal static string TypeKey(TypeReference type)
        {
            if (type is FunctionPointerType pointer)
            {
                return $"function({pointer.CallingConvention},{pointer.HasThis},{pointer.ExplicitThis}," +
                    string.Join(",", pointer.Parameters.Select(p => TypeKey(p.ParameterType))) + ")->" + TypeKey(pointer.ReturnType);
            }
            if (type is GenericParameter p)
            {
                return (p.Type == GenericParameterType.Type ? "!" : "!!") + p.Position;
            }

            if (type is GenericInstanceType generic)
            {
                return TypeKey(generic.ElementType) + "<" + string.Join(",", generic.GenericArguments.Select(TypeKey)) + ">";
            }

            if (type is ArrayType array)
            {
                return TypeKey(array.ElementType) + (array.Rank == 1 && !array.IsVector ? "[*]" : "[" + new string(',', array.Rank - 1) + "]");
            }

            if (type is ByReferenceType byRef)
            {
                return TypeKey(byRef.ElementType) + "&";
            }

            if (type is PointerType dataPointer)
            {
                return TypeKey(dataPointer.ElementType) + "*";
            }

            var scope = PackageAssemblies.Scope(type);
            var custom = type.Scope is ModuleDefinition definitionScope ? PackageAssemblies.CustomScopeId(definitionScope) : 0;
            string identity = custom == 0 ? scope.FullName : scope.FullName + "\0context:" + custom.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (type.GetElementType().Scope is ModuleReference module &&
                (module is ModuleDefinition definition ? !definition.IsMain : module.Name != type.Module.Assembly.MainModule.Name))
            {
                // Private definitions (including <Module>) may be repeated in different modules.
                return identity + "\0" + module.Name + ":" + type.FullName;
            }
            string prefix = PackageAssemblies.IsFramework(scope) ? ManagedBcl.FrameworkScopeKey(type, scope) : identity;
            string name = type.FullName;
            if (type.MetadataToken.RID == 0 || type is TypeSpecification) return prefix + ":" + name;

            // Cache only the final composition. Recheck the scope and name so load contexts and
            // mutable metadata keep their normal identity, and let unloaded metadata be collected.
            if (namedTypeKeys.TryGetValue(type, out var cached) && cached.Scope == prefix && cached.Name == name)
                return cached.Value;
            string key = prefix + ":" + name;
            namedTypeKeys.AddOrUpdate(type, new(prefix, name, key));
            return key;
        }

        private static TypeReference OpenInstance(TypeDefinition definition)
        {
            if (!definition.HasGenericParameters)
            {
                return definition;
            }

            var type = new GenericInstanceType(definition);
            foreach (var parameter in definition.GenericParameters)
            {
                type.GenericArguments.Add(parameter);
            }

            return type;
        }

        // Catalog definitions describe framework signatures. Only package definitions can be
        // selected as executable IL or used to allocate a guest object.
        private TypeDefinition? HierarchyDefinition(TypeReference type, bool frameworkMetadata) =>
            FindGuestType(type) ?? (frameworkMetadata || ManagedBcl.IsBigIntegerType(type) ? ManagedBcl.FrameworkTypeDefinition(type) : null);

        internal IEnumerable<(TypeReference Type, TypeDefinition Definition)> Ancestors(TypeReference type, bool frameworkMetadata = false,
            bool frameworkOnly = false)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while ((frameworkOnly ? ManagedBcl.FrameworkTypeDefinition(type) : HierarchyDefinition(type, frameworkMetadata)) is { } definition)
            {
                if (!visited.Add(TypeKey(type)) || visited.Count > 256)
                {
                    throw new VmFaultException($"Invalid inheritance chain in {definition.FullName}.");
                }

                yield return (type, definition);
                if (definition.BaseType is null)
                {
                    yield break;
                }

                type = ResolveType(definition.BaseType, GenericContext.For(type));
            }
        }

        internal object? Box(object? value, TypeReference type)
        {
            if (value == null) return null;
            type = NullableElement(type) ?? type;
            var converted = ConvertValue(value, type, GenericContext.Empty);
            var boxed = ManagedBcl.BoxBoundEnum(converted, type);
            if (!type.IsValueType || !ReferenceEquals(boxed, value)) return boxed;
            var copy = Copy(boxed);
            // Some immutable framework values share an interpreter representation.
            // Boxing still allocates a distinct object whose identity the guest can observe.
            return ReferenceEquals(copy, boxed) ? CloneBox(boxed!) : copy;
        }

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_HOST
        private static readonly Lazy<System.Reflection.MethodInfo> MemberwiseCloneMethod =
            new(() => PortableHostReflection.Method(typeof(object), "MemberwiseClone"));
        private static object CloneBox(object value) =>
            PortableHostReflection.Invoke(MemberwiseCloneMethod.Value, value)!;
#else
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
        private static extern object CloneBox(object value);
#endif

        public object? Copy(object? value)
        {
            if (value is GuestHandle handle)
            {
                return new GuestHandle(handle.Entry);
            }

            if (value is GuestEnum item)
            {
                return new GuestEnum(item.Type, item.Definition, item.Value);
            }
            if (value is ManagedBcl.GuestInterfaceMapping mapping)
            {
                return (object)mapping;
            }
            if (value is not GuestObject { IsStruct: true } source)
            {
                return ManagedBcl.CopyValue(value);
            }

            var copy = new GuestObject(source.Type, true);
            if (!source.TryCopySingle(this, copy)) CopyFields(source, copy);
            return copy;
        }

        private void CopyFields(GuestObject source, GuestObject destination)
        {
            if (ReferenceEquals(source, destination))
            {
                return;
            }

            if (source.Bytes != null)
            {
                ChargeBlock(source.Bytes.Length);
            }

            destination.Fields.Clear();
            destination.Bytes = source.Bytes?.ToArray();
            if (source.InlineElements is { } items)
            {
                ChargeBlock(items.Length);
                destination.InlineElements = (Array)ShallowClone(items);
            }
            else
            {
                destination.InlineElements = null;
            }
            foreach (var (field, value) in source.Fields)
            {
                var fieldType = ResolveType(field.FieldType, GenericContext.For(source.Type));
                destination.Fields.Add(field, fieldType.IsValueType ? Copy(value) : value);
            }
        }

        internal object ShallowClone(object instance)
        {
            if (instance is GuestObject source && source.FrameworkBase == null)
            {
                var clone = AllocateObject(source.Type, source.IsStruct);
                clone.ExceptionState = source.ExceptionState;
                CopyFields(source, clone);
                ManagedBcl.CopyEncodingState(source, clone);
                return clone;
            }
            if (instance is Array array)
            {
                var clone = (Array)array.Clone();
                if (ArrayElementType(array) is { } element)
                {
                    arrayTypes.Add(clone, element);
                    if (element.IsValueType && clone is object?[] slots)
                    {
                        for (int i = 0; i < slots.Length; i++)
                        {
                            slots[i] = Copy(slots[i]);
                        }
                    }
                }
                return clone;
            }
            if (instance is ValueType or GuestEnum || ManagedBcl.TupleAddress(instance) != null)
            {
                return Copy(instance)!;
            }

            throw new VmFaultException("Unsupported framework object in MemberwiseClone.");
        }

        public object? Default(TypeReference type, GenericContext generics)
        {
            type = ResolveType(type, generics);
            if (type is ArrayType or ByReferenceType or FunctionPointerType)
            {
                return null;
            }
            if (type is PointerType)
            {
                return (nint)0;
            }

            if (type is GenericParameter)
            {
                throw new VmFaultException($"Unbound generic parameter '{type}'.");
            }

            var definition = FindGuestType(type);
            if (definition == null && ManagedBcl.DefaultReflectionHandle(type) is { } handle)
            {
                return handle;
            }
            if (definition?.IsEnum == true)
            {
                return new GuestEnum(type, definition, Default(EnumStorage(definition), GenericContext.Empty)!);
            }

            if (definition?.IsValueType == true || FrameworkInlineLength(type) != 0 && InlineShape(type) != null)
            {
                return NewStructStorage(type);
            }

            if (definition != null)
            {
                return null;
            }

            return type.MetadataType switch
            {
                MetadataType.Boolean => false,
                MetadataType.Char => '\0',
                MetadataType.Byte => (byte)0,
                MetadataType.SByte => (sbyte)0,
                MetadataType.Int16 => (short)0,
                MetadataType.UInt16 => (ushort)0,
                MetadataType.Int32 => 0,
                MetadataType.UInt32 => 0u,
                MetadataType.Int64 => 0L,
                MetadataType.UInt64 => 0UL,
                MetadataType.Single => 0f,
                MetadataType.Double => 0d,
                MetadataType.IntPtr => (nint)0,
                MetadataType.UIntPtr => (nuint)0,
                MetadataType.ValueType when type.FullName == HandleType => new GuestHandle(null),
                MetadataType.ValueType when ManagedBcl.IsInterfaceMapping(type) => new ManagedBcl.GuestInterfaceMapping(type),
                MetadataType.ValueType when ManagedBcl.IsParameterModifier(type) => default(ParameterModifier),
                MetadataType.ValueType when ManagedBcl.IsDictionaryEntry(type) => default(System.Collections.DictionaryEntry),
                MetadataType.ValueType when ManagedBcl.IsArgumentHandle(type) => default(GuestArgumentHandle),
                MetadataType.ValueType when ManagedBcl.IsArgumentIterator(type) => default(GuestArgumentIterator),
                MetadataType.ValueType when ManagedBcl.IsCancellationToken(type) => CancellationToken.None,
                MetadataType.ValueType when ManagedBcl.IsCancellationRegistration(type) => default(ManagedBcl.GuestCancellationRegistration),
                MetadataType.ValueType when type.FullName == "System.Half" && ManagedBcl.ScalarPlatformType(type) => default(Half),
                MetadataType.ValueType when type.FullName == "System.Int128" && ManagedBcl.ScalarPlatformType(type) => default(Int128),
                MetadataType.ValueType when type.FullName == "System.UInt128" && ManagedBcl.ScalarPlatformType(type) => default(UInt128),
                MetadataType.ValueType when ManagedBcl.IsBigIntegerType(type) => default(BigInteger),
                MetadataType.ValueType when type.FullName == "System.Guid" && ManagedBcl.ScalarPlatformType(type) => Guid.Empty,
                MetadataType.ValueType when type.FullName == "System.Decimal" && ManagedBcl.ScalarPlatformType(type) => decimal.Zero,
                MetadataType.ValueType when type.FullName == "System.TimeSpan" && ManagedBcl.ScalarPlatformType(type) => TimeSpan.Zero,
                MetadataType.ValueType when type.FullName == "System.DateTime" && ManagedBcl.ScalarPlatformType(type) => default(DateTime),
                MetadataType.ValueType when type.FullName == "System.DateTimeOffset" && ManagedBcl.ScalarPlatformType(type) => default(DateTimeOffset),
                MetadataType.ValueType when ManagedBcl.IsOSPlatformType(type) => default(OSPlatform),
                MetadataType.ValueType when type.FullName == "System.Text.Rune" && ManagedBcl.ScalarPlatformType(type) => default(Rune),
                MetadataType.ValueType when type.FullName == "System.Index" && ManagedBcl.IsIndexOrRange(type) => default(Index),
                MetadataType.ValueType when type.FullName == "System.Range" && ManagedBcl.IsIndexOrRange(type) => default(Range),
                MetadataType.ValueType when type.FullName == "System.ValueTuple" => ManagedBcl.DefaultTuple(this, type),
                MetadataType.GenericInstance when type.IsValueType => ManagedBcl.DefaultSpan(type) ?? ManagedBcl.DefaultPair(this, type) ??
                    ManagedBcl.DefaultTuple(this, type) ?? ManagedBcl.DefaultTaskValue(this, type) ?? ManagedBcl.DefaultMemoryView(type) ??
                    ManagedBcl.DefaultArraySegment(type) ?? ManagedBcl.DefaultInvocationListEnumerator(type) ??
                    ManagedBcl.DefaultLinkedListEnumerator(type) ?? ManagedBcl.DefaultChannelEnumerationValue(type),
                MetadataType.ValueType => ManagedBcl.DefaultTaskValue(this, type),
                _ => null
            };
        }

        private static TypeReference EnumStorage(TypeDefinition type) =>
            type.Fields.Single(f => !f.IsStatic && f.Name == "value__").FieldType;

        public bool IsInstance(object? value, TypeReference type, GenericContext generics)
        {
            if (value is null)
            {
                return false;
            }

            type = ResolveType(type, generics);
            if (type.MetadataType == MetadataType.Object)
            {
                return true;
            }

            if (NullableElement(type) is { } underlying)
            {
                return IsInstance(value, underlying, GenericContext.Empty);
            }

            if (value is GuestEnum item)
            {
                return TypeKey(item.Type) == TypeKey(type) ||
                    PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)) &&
                    type.FullName is "System.Enum" or "System.ValueType" or "System.IComparable" or
                        "System.IFormattable" or "System.IConvertible" or "System.ISpanFormattable";
            }
            if (value is GuestHandle)
            {
                return type.FullName is HandleType or "System.ValueType" && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type));
            }

            if (value is GuestObject guest)
            {
                return IsGuestAssignable(guest.Type, type);
            }

            if (value is GuestRectangularArray rectangular)
            {
                return IsGuestAssignable(rectangular.Type, type);
            }
            if (value is Array array && ArrayElementType(array) is { } element)
            {
                return IsGuestAssignable(new ArrayType(element), type);
            }
            return ManagedBcl.IsVariantInstance(this, value, type) || ManagedBcl.IsInstance(value, type);
        }

        public object? ConvertValue(object? value, TypeReference type, GenericContext generics)
        {
            type = ResolveType(type, generics);
            // Exact storage representations still need value-copy semantics.
            if ((value is Int128 && type.FullName == "System.Int128" ||
                 value is UInt128 && type.FullName == "System.UInt128") && ManagedBcl.IsWideNumericType(type))
                return Copy(value);
            if (value is GuestObject { IsStruct: true } structure && ReferenceEquals(structure.Type, type) &&
                type is TypeDefinition { IsValueType: true, IsEnum: false, IsExplicitLayout: false } &&
                assemblies.IsFixedImage(type.Module))
                return Copy(structure);
            if (ManagedBcl.TryUnwrapBoundEnum(value, type, out var enumNumber))
            {
                return enumNumber;
            }

            if (value != null && ManagedBcl.InvalidSpanConversion(value, type))
            {
                throw new VmFaultException("Cannot convert a span or its enumerator to an unrelated type.");
            }

            if (type is FunctionPointerType)
            {
                return value switch
                {
                    VmFunction or null => value,
                    // A guest can store an integer cast, but calli only dispatches a VmFunction.
                    nint n => n == 0 ? null : n,
                    nuint n => n == 0 ? null : unchecked((nint)n),
                    _ => throw new VmFaultException("Expected a managed method handle.")
                };
            }
            if (type is PointerType)
            {
                return value switch
                {
                    VmReference or VmPointer or VmFunction or nint => value,
                    nuint bits => unchecked((nint)bits),
                    null => (nint)0,
                    _ => throw new VmFaultException("Invalid pointer value.")
                };
            }
            if (type is ByReferenceType byref)
            {
                if (value is null || value is nint zero && zero == 0)
                {
                    return null;
                }

                return value is VmReference address ? address.Typed(byref.ElementType) :
                                    throw new InvalidCastException("Expected a managed address.");
            }

            if (type.MetadataType == MetadataType.Void)
            {
                return null;
            }
            if (FrameworkInlineLength(type) != 0 && InlineShape(type) != null)
            {
                if (value is not GuestObject inline || TypeKey(inline.Type) != TypeKey(type))
                {
                    throw new InvalidCastException(type.FullName);
                }

                return Copy(inline);
            }

            if (value is null)
            {
                return null;
            }

            if (value is GuestArgumentHandle || ManagedBcl.IsArgumentHandle(type))
            {
                return value is GuestArgumentHandle && ManagedBcl.IsArgumentHandle(type) ? value :
                                throw new InvalidCastException("A variable-argument cookie cannot be converted to another type.");
            }
            if (value is GuestArgumentIterator || ManagedBcl.IsArgumentIterator(type))
            {
                return value is GuestArgumentIterator && ManagedBcl.IsArgumentIterator(type) ? value :
                                throw new InvalidCastException("An argument iterator cannot be converted to another type.");
            }
            if (value is VmTypedReference || type.MetadataType == MetadataType.TypedByReference)
            {
                return value is VmTypedReference && type.MetadataType == MetadataType.TypedByReference ? value :
                                throw new InvalidCastException("A typed reference cannot be converted to another type.");
            }

            if (type.MetadataType == MetadataType.Object || type is GenericParameter)
            {
                return value;
            }
            if (type.FullName == HandleType && PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                return value is GuestHandle handle ? new GuestHandle(handle.Entry) : throw new InvalidCastException(type.FullName);
            }
            if (ManagedBcl.IsInterfaceMapping(type))
            {
                return value is ManagedBcl.GuestInterfaceMapping mapping ? (object)mapping : throw new InvalidCastException(type.FullName);
            }
            if (ManagedBcl.IsIndexOrRange(type) || ManagedBcl.IsParameterModifier(type))
            {
                return ManagedBcl.IsInstance(value, type) ? Copy(value) : throw new InvalidCastException(type.FullName);
            }

            if (ManagedBcl.IsWideNumericType(type) || ManagedBcl.IsBigIntegerType(type))
            {
                return ManagedBcl.IsInstance(value, type) ? Copy(value) : throw new InvalidCastException(type.FullName);
            }

            if (NullableElement(type) is { } underlying)
            {
                return ConvertValue(value, underlying, GenericContext.Empty);
            }

            if (FindGuestType(type) is { } definition)
            {
                if (definition.IsEnum)
                {
                    var numeric = ConvertValue(value, EnumStorage(definition), GenericContext.Empty);
                    return new GuestEnum(type, definition, numeric!);
                }

                if (!IsInstance(value, type, GenericContext.Empty))
                {
                    throw new InvalidCastException(type.FullName);
                }

                return definition.IsValueType ? Copy(value) : value;
            }
            return type.MetadataType switch
            {
                MetadataType.Boolean => Integral(value) != 0,
                MetadataType.Char => (char)Integral(value),
                MetadataType.SByte => (sbyte)Integral(value),
                MetadataType.Byte => (byte)Integral(value),
                MetadataType.Int16 => (short)Integral(value),
                MetadataType.UInt16 => (ushort)Integral(value),
                MetadataType.Int32 => (int)Integral(value),
                MetadataType.UInt32 => (uint)Integral(value),
                MetadataType.Int64 => Integral(value),
                MetadataType.UInt64 => (ulong)Integral(value),
                MetadataType.IntPtr or MetadataType.UIntPtr when value is VmFunction or VmReference or VmPointer => value,
                MetadataType.IntPtr => (nint)Integral(value),
                MetadataType.UIntPtr => (nuint)Integral(value),
                MetadataType.Single => Convert.ToSingle(value),
                MetadataType.Double => Convert.ToDouble(value),
                MetadataType.String => (string)value,
                _ => value
            };
        }

        private static long Integral(object value) => value switch
        {
            GuestEnum item => Integral(item.Value),
            ulong u => unchecked((long)u),
            nint n => (long)n,
            nuint u => unchecked((long)u),
            float f => (long)f,
            double d => (long)d,
            _ => Convert.ToInt64(value)
        };

        public Array NewArray(TypeReference element, GenericContext generics, int length, bool initializeValueElements = true)
        {
            if (length < 0)
            {
                throw new OverflowException();
            }

            if (length > 1_000_000)
            {
                throw new VmLimitException("Mod array length exceeds the per-allocation limit.");
            }

            element = ResolveType(element, generics);
            if (ManagedBcl.IsSpanLikeType(element) || ManagedBcl.IsArgumentListType(element))
            {
                throw new TypeLoadException("Cannot create an array of spans.");
            }

            Array array = element.MetadataType switch
            {
                MetadataType.Boolean => new bool[length],
                MetadataType.Char => new char[length],
                MetadataType.Byte => new byte[length],
                MetadataType.SByte => new sbyte[length],
                MetadataType.UInt16 => new ushort[length],
                MetadataType.Int16 => new short[length],
                MetadataType.UInt32 => new uint[length],
                MetadataType.Int32 => new int[length],
                MetadataType.UInt64 => new ulong[length],
                MetadataType.Int64 => new long[length],
                MetadataType.Single => new float[length],
                MetadataType.Double => new double[length],
                MetadataType.ValueType when element.FullName == "System.Half" && ManagedBcl.ScalarPlatformType(element) => new Half[length],
                MetadataType.ValueType when element.FullName == "System.Int128" && ManagedBcl.ScalarPlatformType(element) => new Int128[length],
                MetadataType.ValueType when element.FullName == "System.UInt128" && ManagedBcl.ScalarPlatformType(element) => new UInt128[length],
                MetadataType.ValueType when ManagedBcl.IsBigIntegerType(element) => new BigInteger[length],
                MetadataType.String => new string?[length],
                _ => new object?[length]
            };
            if (initializeValueElements && array.GetType() == typeof(object[]) && element.IsValueType)
            {
                for (int i = 0; i < length; i++)
                {
                    array.SetValue(Default(element, GenericContext.Empty), i);
                }
            }

            arrayTypes.Add(array, element);
            return array;
        }

        internal TypeReference? ArrayElementType(Array array) => arrayTypes.TryGetValue(array, out var type) ? type : null;

        private readonly AssemblyTypeCache<string, Array> emptyArrays = new();

        internal Array EmptyArray(TypeReference element, GenericContext generics)
        {
            element = ResolveType(element, generics);
            var key = TypeKey(element);
            var arrays = emptyArrays.For(element);
            if (!arrays.TryGetValue(key, out var array))
                arrays.Add(key, array = NewArray(element, GenericContext.Empty, 0));
            return array;
        }

        internal Array TrackScalarArray(ArrayType type, Array array)
        {
            if (array.Length > 1_000_000)
            {
                throw new VmLimitException("Mod array length exceeds the per-allocation limit.");
            }

            arrayTypes.GetValue(array, _ => type.ElementType);
            return array;
        }

        public VmReference Unbox(object? value, TypeReference type, GenericContext generics)
        {
            type = ResolveType(type, generics);
            if (NullableElement(type) is { } underlying)
            {
                if (value is not null && !IsInstance(value, underlying, GenericContext.Empty))
                {
                    throw new InvalidCastException(type.FullName);
                }
                // The box has the layout of T, never Nullable<T>. Provide an
                // address to the reconstructed nullable value for IL 'unbox'.
                object? nullable = Copy(value);
                return new(() => nullable, v => nullable = ConvertValue(v, type, GenericContext.Empty));
            }
            if (value is null)
            {
                throw new NullReferenceException();
            }

            if (!CanUnbox(value, type))
            {
                throw new InvalidCastException(type.FullName);
            }

            if (value is GuestObject destination)
            {
                return new(() => destination, v => CopyFields((GuestObject)v!, destination));
            }
            if (ManagedBcl.TupleAddress(value) is { } tuple)
            {
                return tuple;
            }
            if (ManagedBcl.InvocationListEnumeratorAddress(value) is { } enumerator)
            {
                return enumerator;
            }

            if (value is GuestEnum item)
            {
                return new(() => ConvertValue(item.Value, type, GenericContext.Empty),
                    v => item.Value = ConvertValue(v, EnumStorage(item.Definition), GenericContext.Empty)!);
            }

            var address = value switch
            {
                bool => BoxRef<bool>(value),
                char => BoxRef<char>(value),
                byte => BoxRef<byte>(value),
                sbyte => BoxRef<sbyte>(value),
                short => BoxRef<short>(value),
                ushort => BoxRef<ushort>(value),
                int => BoxRef<int>(value),
                uint => BoxRef<uint>(value),
                long => BoxRef<long>(value),
                ulong => BoxRef<ulong>(value),
                float => BoxRef<float>(value),
                double => BoxRef<double>(value),
                Half => BoxRef<Half>(value),
                Int128 => BoxRef<Int128>(value),
                UInt128 => BoxRef<UInt128>(value),
                BigInteger => BoxRef<BigInteger>(value),
                Guid => BoxRef<Guid>(value),
                decimal => BoxRef<decimal>(value),
                TimeSpan => BoxRef<TimeSpan>(value),
                DateTime => BoxRef<DateTime>(value),
                DateTimeOffset => BoxRef<DateTimeOffset>(value),
                OSPlatform => BoxRef<OSPlatform>(value),
                Rune => BoxRef<Rune>(value),
                Index => BoxRef<Index>(value),
                Range => BoxRef<Range>(value),
                ParameterModifier => BoxRef<ParameterModifier>(value),
                ManagedBcl.GuestInterfaceMapping => BoxRef<ManagedBcl.GuestInterfaceMapping>(value),
                ManagedBcl.GuestCancellationRegistration => BoxRef<ManagedBcl.GuestCancellationRegistration>(value),
                _ => throw new VmFaultException($"Unsupported boxed address '{type}'.")
            };

            if (FindGuestType(type) is not { IsEnum: true } enumType)
            {
                return address;
            }
            return new(() => ConvertValue(address.Value, type, GenericContext.Empty),
                v => address.Value = ConvertValue(v, EnumStorage(enumType), GenericContext.Empty));

            static VmReference BoxRef<T>(object box) where T : struct =>
                new(() => System.Runtime.CompilerServices.Unsafe.Unbox<T>(box),
                    v => System.Runtime.CompilerServices.Unsafe.Unbox<T>(box) = (T)v!, owner: box);
        }
    }
}
