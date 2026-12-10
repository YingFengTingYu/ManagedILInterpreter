using System.Collections;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record LegacyList(TypeReference Type, ArrayList Items) : IFrameworkValue;
        private sealed record LegacyCursor(TypeReference Type, IEnumerator Items) : IFrameworkValue;
        private sealed record LegacyMap(TypeReference Type, Hashtable Items) : IFrameworkValue;
        private sealed record MutableText(TypeReference Type, StringBuilder Text) : IFrameworkValue;
        private sealed record StringKeys(TypeReference Type, StringComparer Comparer) : IFrameworkValue, IEqualityComparer<object?>
        {
            bool IEqualityComparer<object?>.Equals(object? x, object? y) => Comparer.Equals((string?)x, (string?)y);
            int IEqualityComparer<object?>.GetHashCode(object? value) => value == null ? 0 : Comparer.GetHashCode((string)value);
        }

        // Hashtable must route guest object equality/hash overrides through the interpreter.
        private sealed class UntypedKeys(ManagedVm vm, TypeReference contract, object? supplied) : IEqualityComparer
        {
            private readonly GuestKeyComparer defaults = new(vm, contract.Module.TypeSystem.Object);
            private readonly MethodReference equal = EqualitySite(contract);
            private readonly MethodReference hash = KeyMethod(contract, "GetHashCode", contract.Module.TypeSystem.Int32, contract.Module.TypeSystem.Object);

            private static MethodReference EqualitySite(TypeReference contract)
            {
                var types = contract.Module.TypeSystem;
                var site = KeyMethod(contract, "Equals", types.Boolean, types.Object);
                site.Parameters.Add(new ParameterDefinition(types.Object));
                return site;
            }

            public new bool Equals(object? a, object? b) => supplied switch
            {
                StringKeys keys when a is string x && b is string y => keys.Comparer.Equals(x, y),
                null or StringKeys => defaults.Equals(a, b),
                _ => (bool)vm.Call(equal, GenericContext.Empty, supplied, [a, b], true)!
            };
            public int GetHashCode(object value) => supplied switch
            {
                StringKeys keys when value is string s => keys.Comparer.GetHashCode(s),
                null or StringKeys => defaults.GetHashCode(value),
                _ => (int)vm.Call(hash, GenericContext.Empty, supplied, [value], true)!
            };
        }

        private static bool TryLegacyCollection(ManagedVm vm, MethodReference method, object? target, object?[] args,
            bool construct, out object? result)
        {
            result = null;
            var owner = method.DeclaringType.FullName;
            if (target is StringKeys comparison && method.HasThis && !method.ExplicitThis &&
                !method.HasGenericParameters && method.CallingConvention == MethodCallingConvention.Default && method is not MethodSpecification &&
                IsFrameworkGeneric(method.DeclaringType, "System.Collections.Generic.IComparer`1", method.Module.TypeSystem.String) &&
                method.Name == "Compare" && Matches(method.ReturnType, method.Module.TypeSystem.Int32) &&
                method.Parameters.Count == 2 && method.Parameters.All(p => Matches(p.ParameterType, method.Module.TypeSystem.String)))
            {
                result = comparison.Comparer.Compare((string?)args[0], (string?)args[1]);
                return true;
            }
            if (owner is "System.Array" or "System.ICloneable" && method.Name == "Clone" && method.HasThis &&
                method.Parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Object && ValidScalarSignature(method))
            {
                if (target is Array vector)
                {
                    vm.ChargeBlock(vector.Length);
                    var clone = (Array)vector.Clone();
                    if (vm.ArrayElementType(vector) is { } element)
                    {
                        vm.TrackScalarArray(new ArrayType(element), clone);
                        if (element.IsValueType && clone.GetType() == typeof(object[]))
                        {
                            CopyArray(vm, vector, 0, clone, 0, vector.Length);
                        }
                    }
                    result = clone; return true;
                }
                if (target is GuestRectangularArray rect)
                {
                    var copy = vm.AllocateRectangularArray(rect.Type, Enumerable.Range(0, rect.Rank).Select(rect.Length).ToArray(),
                        Enumerable.Range(0, rect.Rank).Select(rect.LowerBound).ToArray());
                    CopyArray(vm, rect.Storage, 0, copy.Storage, 0, rect.Storage.Length);
                    result = copy; return true;
                }
            }
            if (owner == "System.Runtime.CompilerServices.RuntimeHelpers" && method is GenericInstanceMethod { GenericArguments.Count: 1 } generic &&
                method.Name == "IsReferenceOrContainsReferences" && !method.HasThis && !method.ExplicitThis && method.Parameters.Count == 0 &&
                method.ReturnType.MetadataType == MetadataType.Boolean && ScalarPlatformType(method.DeclaringType))
            {
                result = ContainsReferences(vm, generic.GenericArguments[0], 0);
                return true;
            }
            if (owner is not ("System.StringComparer" or "System.Collections.HashHelpers" or "System.Collections.IEqualityComparer" or "System.Collections.ArrayList"
                or "System.Collections.Hashtable" or "System.Text.StringBuilder" or "System.Collections.IEnumerable" or "System.Collections.IEnumerator") &&
                !(target is MutableText && owner == "System.Object"))
            {
                return false;
            }

            if (!ValidScalarSignature(method))
            {
                return false;
            }

            if (!method.HasThis && method.FullName is "System.Int32 System.Collections.HashHelpers::GetPrime(System.Int32)" or
                            "System.Int32 System.Collections.HashHelpers::ExpandPrime(System.Int32)")
            {
                int minimum = (int)args[0]!;
                if (minimum < 0)
                {
                    throw new ArgumentException("Hash table capacity must be nonnegative.");
                }

                CheckLength(minimum);
                if (method.Name == "ExpandPrime")
                {
                    minimum *= 2;
                }

                result = PrimeCapacity(minimum);
                return true;
            }
            if (owner == "System.StringComparer" && !method.HasThis && method.Parameters.Count == 0 &&
                method.ReturnType.FullName == "System.StringComparer")
            {
                var comparer = method.Name switch
                {
                    "get_InvariantCultureIgnoreCase" => vm.Profile.InvariantGlobalization ? StringComparer.OrdinalIgnoreCase : StringComparer.InvariantCultureIgnoreCase,
                    "get_CurrentCultureIgnoreCase" => vm.Profile.InvariantGlobalization ? StringComparer.OrdinalIgnoreCase : StringComparer.CurrentCultureIgnoreCase,
                    "get_InvariantCulture" => vm.Profile.InvariantGlobalization ? StringComparer.Ordinal : StringComparer.InvariantCulture,
                    "get_CurrentCulture" => vm.Profile.InvariantGlobalization ? StringComparer.Ordinal : StringComparer.CurrentCulture,
                    "get_OrdinalIgnoreCase" => StringComparer.OrdinalIgnoreCase,
                    "get_Ordinal" => StringComparer.Ordinal,
                    _ => null
                };
                if (comparer == null)
                {
                    return false;
                }

                result = vm.LegacyStringComparers.GetValueOrDefault(method.Name);
                if (result == null)
                {
                    vm.LegacyStringComparers[method.Name] = result = new StringKeys(method.ReturnType, comparer);
                }

                return true;
            }
            if (!method.HasThis)
            {
                return false;
            }
            if (owner == "System.StringComparer" && target is StringKeys strings)
            {
                switch (method.FullName)
                {
                    case "System.Boolean System.StringComparer::Equals(System.String,System.String)":
                        result = strings.Comparer.Equals((string?)args[0], (string?)args[1]); return true;
                    case "System.Int32 System.StringComparer::Compare(System.String,System.String)":
                        result = strings.Comparer.Compare((string?)args[0], (string?)args[1]); return true;
                    case "System.Int32 System.StringComparer::GetHashCode(System.String)":
                        result = strings.Comparer.GetHashCode((string)args[0]!); return true;
                }
            }

            if (construct)
            {
                int capacity = args is [int n, ..] ? n : 0;
                if (capacity < 0)
                {
                    throw new ArgumentOutOfRangeException("capacity");
                }

                CheckLength(capacity);
                switch (method.FullName)
                {
                    case "System.Void System.Collections.ArrayList::.ctor()":
                    case "System.Void System.Collections.ArrayList::.ctor(System.Int32)":
                        result = new LegacyList(method.DeclaringType, new ArrayList(capacity)); return true;
                    case "System.Void System.Collections.Hashtable::.ctor(System.Collections.IEqualityComparer)":
                    case "System.Void System.Collections.Hashtable::.ctor(System.Int32,System.Collections.IEqualityComparer)":
                        var contract = method.Parameters[^1].ParameterType;
                        var supplied = args[^1];
                        if (supplied != null && supplied is not StringKeys && !vm.IsInstance(supplied, contract, GenericContext.Empty))
                        {
                            throw new InvalidCastException(contract.FullName);
                        }

                        result = new LegacyMap(method.DeclaringType, new Hashtable(capacity, new UntypedKeys(vm, contract, supplied))); return true;
                    case "System.Void System.Text.StringBuilder::.ctor()":
                    case "System.Void System.Text.StringBuilder::.ctor(System.Int32)":
                        result = new MutableText(method.DeclaringType, new StringBuilder(capacity, MaxCollectionLength)); return true;
                    case "System.Void System.Text.StringBuilder::.ctor(System.String)":
                        string? initial = (string?)args[0];
                        CheckLength(initial?.Length ?? 0);
                        var text = new StringBuilder(Math.Max(16, initial?.Length ?? 0), MaxCollectionLength);
                        result = new MutableText(method.DeclaringType, text.Append(initial)); return true;
                }
                return false;
            }
            if (target is StringKeys keys)
            {
                switch (method.FullName)
                {
                    case "System.Boolean System.Collections.IEqualityComparer::Equals(System.Object,System.Object)":
                        result = args is [string x, string y] ? keys.Comparer.Equals(x, y) : ObjectKeyEquals(vm, args[0], args[1]);
                        return true;
                    case "System.Int32 System.Collections.IEqualityComparer::GetHashCode(System.Object)":
                        var key = args[0] ?? throw new ArgumentNullException("obj");
                        result = key is string s ? keys.Comparer.GetHashCode(s) : new GuestKeyComparer(vm, method.Module.TypeSystem.Object).GetHashCode(key);
                        return true;
                }
            }
            if (target is LegacyMap map)
            {
                switch (method.FullName)
                {
                    case "System.Object System.Collections.Hashtable::get_Item(System.Object)": result = map.Items[args[0]!]; return true;
                    case "System.Void System.Collections.Hashtable::Add(System.Object,System.Object)":
                        CheckLength(map.Items.Count + 1); map.Items.Add(args[0]!, args[1]); return true;
                    case "System.Void System.Collections.Hashtable::Remove(System.Object)": map.Items.Remove(args[0]!); return true;
                }
            }
            if (target is LegacyList list)
            {
                switch (method.FullName)
                {
                    case "System.Int32 System.Collections.ArrayList::Add(System.Object)":
                        CheckLength(list.Items.Count + 1); result = list.Items.Add(args[0]); return true;
                    case "System.Object System.Collections.ArrayList::get_Item(System.Int32)": result = list.Items[(int)args[0]!]; return true;
                    case "System.Int32 System.Collections.ArrayList::get_Count()": result = list.Items.Count; return true;
                    case "System.Collections.IEnumerator System.Collections.ArrayList::GetEnumerator()":
                    case "System.Collections.IEnumerator System.Collections.IEnumerable::GetEnumerator()":
                        result = new LegacyCursor(method.ReturnType, list.Items.GetEnumerator()); return true;
                    case "System.Void System.Collections.ArrayList::RemoveAt(System.Int32)": list.Items.RemoveAt((int)args[0]!); return true;
                    case "System.Void System.Collections.ArrayList::CopyTo(System.Int32,System.Array,System.Int32,System.Int32)":
                        int count = (int)args[3]!;
                        if (count > 0)
                        {
                            vm.ChargeBlock(count);
                        }

                        var destination = (Array?)args[1] ?? throw new ArgumentNullException("array");
                        if (destination.GetType() != typeof(object[]))
                        {
                            list.Items.CopyTo((int)args[0]!, destination, (int)args[2]!, count);
                        }
                        else
                        {
                            var slice = list.Items.GetRange((int)args[0]!, count).ToArray();
                            CopyArray(vm, slice, 0, destination, (int)args[2]!, count);
                        }
                        return true;
                }
            }
            if (target is LegacyCursor cursor)
            {
                switch (method.FullName)
                {
                    case "System.Boolean System.Collections.IEnumerator::MoveNext()": result = cursor.Items.MoveNext(); return true;
                    case "System.Object System.Collections.IEnumerator::get_Current()": result = cursor.Items.Current; return true;
                    case "System.Void System.Collections.IEnumerator::Reset()": cursor.Items.Reset(); return true;
                }
            }
            if (target is MutableText buffer)
            {
                if (owner == "System.Text.StringBuilder" && method.ReturnType.FullName == owner)
                {
                    bool line = method.Name == "AppendLine";
                    bool scalar = method.Parameters is [
                        {
                            ParameterType.FullName: "System.Boolean" or "System.Char" or "System.String"
                        or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
                        or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Decimal"
                        }];
                    if (method.Name == "Append" && scalar || line && (args.Length == 0 || method.Parameters is [{ ParameterType.MetadataType: MetadataType.String }]))
                    {
                        var addition = args.Length == 0 ? string.Empty : FormatValue(vm, args[0]);
                        CheckLength(checked(buffer.Text.Length + addition.Length + (line ? Environment.NewLine.Length : 0)));
                        buffer.Text.Append(addition);
                        if (line)
                        {
                            buffer.Text.AppendLine();
                        }

                        result = buffer;
                        return true;
                    }
                }
                switch (method.FullName)
                {
                    case "System.Text.StringBuilder System.Text.StringBuilder::Append(System.Char*,System.Int32)":
                        int valueCount = (int)args[1]!;
                        ArgumentOutOfRangeException.ThrowIfNegative(valueCount);
                        if (valueCount != 0)
                        {
                            CheckLength(checked(buffer.Text.Length + valueCount));
                            buffer.Text.Append(vm.ReadUtf16Memory(vm.AsPointer(args[0]), valueCount));
                        }
                        result = buffer;
                        return true;
                    case "System.Int32 System.Text.StringBuilder::get_Length()": result = buffer.Text.Length; return true;
                    case "System.Text.StringBuilder System.Text.StringBuilder::Clear()":
                        buffer.Text.Clear(); result = buffer; return true;
                    case "System.Text.StringBuilder System.Text.StringBuilder::Replace(System.Char,System.Char)":
                        vm.ChargeBlock(buffer.Text.Length);
                        buffer.Text.Replace((char)args[0]!, (char)args[1]!);
                        result = buffer;
                        return true;
                    case "System.Void System.Text.StringBuilder::set_Length(System.Int32)":
                        int length = (int)args[0]!;
                        if (length > buffer.Text.Length)
                        {
                            CheckLength(length);
                            vm.ChargeBlock(length - buffer.Text.Length);
                        }
                        buffer.Text.Length = length;
                        return true;
                    case "System.Char System.Text.StringBuilder::get_Chars(System.Int32)":
                        result = buffer.Text[(int)args[0]!]; return true;
                    case "System.Void System.Text.StringBuilder::set_Chars(System.Int32,System.Char)":
                        buffer.Text[(int)args[0]!] = (char)args[1]!; return true;
                    case "System.String System.Object::ToString()":
                    case "System.String System.Text.StringBuilder::ToString()": result = buffer.Text.ToString(); return true;
                }
            }
            return false;
        }

        private static int PrimeCapacity(int minimum)
        {
            // Bucket capacities of the .NET Framework / Mono Hashtable and HashSet.
            // Sizes beyond the interpreter's collection limit are rejected before allocation.
            ReadOnlySpan<int> primes = [3, 7, 11, 17, 23, 29, 37, 47, 59, 71, 89, 107, 131, 163, 197, 239,
                293, 353, 431, 521, 631, 761, 919, 1103, 1327, 1597, 1931, 2333, 2801, 3371, 4049, 4861,
                5839, 7013, 8419, 10103, 12143, 14591, 17519, 21023, 25229, 30293, 36353, 43627, 52361,
                62851, 75431, 90523, 108631, 130363, 156437, 187751, 225307, 270371, 324449, 389357,
                467237, 560689, 672827, 807403, 968897];
            int index = primes.BinarySearch(minimum);
            if (index < 0)
            {
                index = ~index;
            }

            if (index >= primes.Length)
            {
                throw new VmLimitException("The next hash table capacity exceeds the mod collection limit.");
            }

            return primes[index];
        }

        internal static bool ContainsReferences(ManagedVm vm, TypeReference type, int depth)
        {
            if (depth > 64)
            {
                throw new VmFaultException("Nested value type layout exceeds the interpreter limit.");
            }

            if (type.IsPrimitive || type is PointerType or FunctionPointerType or ByReferenceType ||
                type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr)
            {
                return false;
            }

            if (vm.FindGuestType(type) is { } definition)
            {
                if (!definition.IsValueType)
                {
                    return true;
                }

                if (definition.IsEnum)
                {
                    return false;
                }

                var context = GenericContext.For(type);
                foreach (var field in definition.Fields)
                {
                    vm.Tick();
                    if (!field.IsStatic && ContainsReferences(vm, vm.ResolveType(field.FieldType, context), depth + 1))
                    {
                        return true;
                    }
                }
                return false;
            }
            if (IsBigIntegerType(type))
            {
                return true;
            }
            if (!type.IsValueType)
            {
                return true;
            }
            if (vm.InlineShape(type) is { } inline)
            {
                return ContainsReferences(vm, inline.Element, depth + 1);
            }

            if (type.IsPrimitive || type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr ||
                IsWideNumericType(type) ||
                type.FullName is "System.Guid" or "System.TimeSpan" or "System.DateTime" or "System.DateTimeOffset" or
                    "System.Decimal" or "System.Index" or "System.Range" or "System.Text.Rune" or "System.ValueTuple" ||
                FrameworkTypeDefinition(type)?.IsEnum == true)
            {
                return false;
            }

            if (TupleFields(type) is { } tupleFields)
            {
                foreach (var field in tupleFields)
                {
                    vm.Tick();
                    if (ContainsReferences(vm, field, depth + 1))
                    {
                        return true;
                    }
                }
                return false;
            }

            if (type is GenericInstanceType closed && (ManagedVm.NullableElement(type) != null || OpenName(type) == PairName))
            {
                return closed.GenericArguments.Any(t => ContainsReferences(vm, t, depth + 1));
            }

            throw new VmFaultException($"No managed-reference layout for '{type.FullName}'.");
        }
    }

    internal partial class ManagedVm
    {
        internal Dictionary<string, object> LegacyStringComparers { get; } = new(StringComparer.Ordinal);
    }
}
