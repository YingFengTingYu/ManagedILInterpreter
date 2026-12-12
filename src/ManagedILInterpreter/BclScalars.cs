using System.Globalization;
using System.Numerics;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool ConvertPrimitive(ManagedVm vm, string method, object? value, out object? result)
        {
            switch (method)
            {
                case "ToBoolean": result = Convert.ToBoolean(value, vm.Profile.CurrentCulture); return true;
                case "ToByte": result = Convert.ToByte(value, vm.Profile.CurrentCulture); return true;
                case "ToSByte": result = Convert.ToSByte(value, vm.Profile.CurrentCulture); return true;
                case "ToInt16": result = Convert.ToInt16(value, vm.Profile.CurrentCulture); return true;
                case "ToUInt16": result = Convert.ToUInt16(value, vm.Profile.CurrentCulture); return true;
                case "ToInt32": result = Convert.ToInt32(value, vm.Profile.CurrentCulture); return true;
                case "ToUInt32": result = Convert.ToUInt32(value, vm.Profile.CurrentCulture); return true;
                case "ToInt64": result = Convert.ToInt64(value, vm.Profile.CurrentCulture); return true;
                case "ToUInt64": result = Convert.ToUInt64(value, vm.Profile.CurrentCulture); return true;
                case "ToSingle": result = Convert.ToSingle(value, vm.Profile.CurrentCulture); return true;
                case "ToDouble": result = Convert.ToDouble(value, vm.Profile.CurrentCulture); return true;
                case "ToChar": result = Convert.ToChar(value, vm.Profile.CurrentCulture); return true;
                case "ToString": result = Convert.ToString(value, vm.Profile.CurrentCulture); return true;
                default: result = null; return false;
            }
        }

        private static bool TryParseNumber(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            var p = method.Parameters;
            if (method.HasThis || !ValidScalarSignature(method) || p.Count == 0 || p.Count != args.Length)
            {
                return false;
            }
            var source = p[0].ParameterType;
            var owner = method.DeclaringType.FullName;
            bool big = IsBigIntegerType(method.DeclaringType);
            if (big && !IsBigIntegerPublicCall(method)) return false;
            bool spanNumber = big || IsWideNumericName(owner) || owner is "System.Int32" or "System.UInt32" or "System.IntPtr" or "System.UIntPtr";
            if (!CapabilityType(source, "System.String") && !(spanNumber && IsSpanType(source) &&
                source is GenericInstanceType span && OpenName(span) == ReadOnlySpanName &&
                (CapabilityType(span.GenericArguments[0], "System.Char") || CapabilityType(span.GenericArguments[0], "System.Byte"))))
            {
                return false;
            }

            int end = p.Count;
            bool attempt = method.Name == "TryParse";
            if (attempt)
            {
                if (!CapabilityType(method.ReturnType, "System.Boolean") || p[^1].ParameterType is not ByReferenceType byref ||
                    !Matches(byref.ElementType, method.DeclaringType) || args[^1] is not (VmReference or null))
                {
                    return false;
                }
                end--;
            }
            else if (!Matches(method.DeclaringType, method.ReturnType))
            {
                return false;
            }
            int index = 1;
            NumberStyles? styles = null;
            if (index < end && CapabilityType(p[index].ParameterType, "System.Globalization.NumberStyles"))
            {
                styles = (NumberStyles)(int)args[index++]!;
            }
            object? provider = null;
            if (index < end && CapabilityType(p[index].ParameterType, "System.IFormatProvider"))
            {
                provider = args[index++];
            }
            if (index != end)
            {
                return false;
            }
            IFormatProvider format = NumberFormatProvider(vm, method.Module, provider);
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_PRIMITIVE
            if (owner != "System.Char" && PortablePrimitiveInteger.TryGet(owner, out var portableInteger))
            {
                result = ParsePortablePrimitiveValue(vm, portableInteger, source, args[0], styles, format, attempt,
                    attempt ? (VmReference?)args[^1] : null);
                return true;
            }
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_DECIMAL
            if (owner == "System.Decimal")
            {
                result = ParsePortableDecimalValue(vm, source, args[0], styles, format, attempt, attempt ? (VmReference?)args[^1] : null);
                return true;
            }
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_WIDE_STORAGE
            if (owner is "System.Int128" or "System.UInt128")
            {
                result = ParsePortableWideIntegerValue(vm, source, args[0], styles, format, owner == "System.Int128", attempt,
                    attempt ? (VmReference?)args[^1] : null);
                return true;
            }
#endif
#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_FLOAT_PARSING
            if (owner is "System.Half" or "System.Single" or "System.Double")
            {
                result = ParsePortableFloatValue(vm, owner, source, args[0], styles, format, attempt, attempt ? (VmReference?)args[^1] : null);
                return true;
            }
#endif
#if NETSTANDARD2_0
            if (!big) return false;
            result = BigIntegerParseValue(vm, source, args[0], styles, format, attempt, attempt ? (VmReference?)args[^1] : null);
#else
            object Parse<T>() where T : struct, INumberBase<T> =>
                ParseNumberValue<T>(vm, source, args[0], styles, format, attempt, attempt ? (VmReference?)args[^1] : null);
            result = owner switch
            {
                BigIntegerName when big => BigIntegerParseValue(vm, source, args[0], styles, format, attempt,
                    attempt ? (VmReference?)args[^1] : null),
                "System.Byte" => Parse<byte>(),
                "System.SByte" => Parse<sbyte>(),
                "System.UInt16" => Parse<ushort>(),
                "System.Int16" => Parse<short>(),
                "System.UInt32" => Parse<uint>(),
                "System.Int32" => Parse<int>(),
                "System.UInt64" => Parse<ulong>(),
                "System.Int64" => Parse<long>(),
                "System.IntPtr" => Parse<nint>(),
                "System.UIntPtr" => Parse<nuint>(),
                "System.Int128" => Parse<Int128>(),
                "System.UInt128" => Parse<UInt128>(),
                "System.Half" => Parse<Half>(),
                "System.Single" => Parse<float>(),
                "System.Double" => Parse<double>(),
                "System.Decimal" => Parse<decimal>(),
                _ => null
            };
#endif
            return result != null;
        }

        private static IFormatProvider NumberFormatProvider(ManagedVm vm, ModuleDefinition module, object? provider) =>
            provider as IFormatProvider ?? (provider == null ? vm.Profile.CurrentCulture : new ModFormatter(vm, module, provider));

        private static bool TryPrimitive(ManagedVm vm, string owner, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method.Name is "Parse" or "TryParse" && TryParseNumber(vm, method, args, out result))
            {
                return true;
            }
            if (TryDirectNumberCreation(vm, method, args, out result) ||
                TryWideBinaryIntegerInstance(vm, method, target, args, out result) ||
                (IsWideNumericName(owner) || target is Half or Int128 or UInt128) &&
                    TryWideNumericCall(vm, method, target, args, out result))
            {
                return true;
            }
            if (owner is not ("System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16"
                or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double" or "System.Char"))
            {
                return false;
            }

            switch (method.Name, args.Length)
            {
                case ("ToUpperOrdinal" or "ToLowerOrdinal", 1) when owner == "System.Char" && !method.HasThis &&
                    ValidScalarSignature(method) && method.ReturnType.MetadataType == MetadataType.Char &&
                    method.Parameters[0].ParameterType.MetadataType == MetadataType.Char && args[0] is char character:
                    result = OrdinalCase(character, method.Name == "ToUpperOrdinal"); return true;
                case ("ToString", 0): result = FormatValue(vm, target); return true;
                case ("ToString", 1) when args[0] is string format && target is IFormattable scalar:
                    result = scalar.ToString(format, vm.Profile.CurrentCulture); return true;
                case ("GetHashCode", 0): result = target!.GetHashCode(); return true;
                case ("Equals", 1): result = Equals(target, args[0]); return true;
                case ("CompareTo", 1) when target is IComparable value: result = value.CompareTo(args[0]); return true;
                case ("Parse", 1) when args[0] is string:
                    return ConvertPrimitive(vm, "To" + method.DeclaringType.Name, args[0], out result);
                case ("TryParse", 2) when args[1] is VmReference output && method.Parameters[0].ParameterType.MetadataType == MetadataType.String:
                    try
                    {
                        if (args[0] is null)
                        {
                            throw new FormatException();
                        }

                        if (!ConvertPrimitive(vm, "To" + method.DeclaringType.Name, args[0], out var parsed))
                        {
                            return false;
                        }

                        output.Value = parsed; result = true;
                    }
                    catch (Exception error) when (error is FormatException or OverflowException)
                    {
                        ConvertPrimitive(vm, "To" + method.DeclaringType.Name, null, out var zero);
                        output.Value = zero; result = false;
                    }
                    return true;
            }
            return false;
        }

        private static bool TryCreateString(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (method.Name != "Create" || method is not GenericInstanceMethod { GenericArguments.Count: 1 } create ||
                method.HasThis || method.ExplicitThis || !CapabilityType(method.DeclaringType, "System.String") ||
                !CapabilityType(method.ReturnType, "System.String") || create.ElementMethod.GenericParameters.Count != 1 ||
                create.Parameters is not [var count, var state, { ParameterType: GenericInstanceType action }] ||
                !CapabilityType(count.ParameterType, "System.Int32") || !Matches(state.ParameterType, create.GenericArguments[0]) ||
                !CapabilityType(action.ElementType, "System.Buffers.SpanAction`2", "System.Memory") ||
                action.GenericArguments is not [var element, var actionState] || !Matches(actionState, state.ParameterType) ||
                !CapabilityType(element, "System.Char") || args is not [int length, var value, var callback])
            {
                return false;
            }
            PortableHostGuards.ThrowIfNull(callback, "action");
            PortableHostGuards.ThrowIfNegative(length);
            if (length == 0) { result = string.Empty; return true; }
            if (callback is not BclDelegate writer) return false;

            CheckLength(length);
            var spanType = new GenericInstanceType(Catalog.Value.Find("System.Private.CoreLib", SpanName)!);
            spanType.GenericArguments.Add(element);
            // The callback may access the terminating NUL at its one-past-end address.
            var chars = (char[])vm.NewArray(element, GenericContext.Empty, checked(length + 1));
            var span = new BclSpan(spanType, chars, 0, length);
            InvokeDelegate(vm, writer, [span, CopyElement(vm, state.ParameterType, value)]);
            vm.ChargeBlock(length);
            result = vm.TrackConstructedString(new string(chars, 0, length));
            return true;
        }

        private static bool TryString(ManagedVm vm, MethodReference method, string? target, object?[] args, out object? result)
        {
            result = null;
            switch (method.Name)
            {
                case "CopyTo" or "TryCopyTo" when method.HasThis && ValidScalarSignature(method) &&
                    args is [BclSpan { ReadOnly: false, Element.MetadataType: MetadataType.Char } output] &&
                    method.Parameters is [var dest] && Matches(dest.ParameterType, output.Type) &&
                    method.ReturnType.MetadataType == (method.Name == "CopyTo" ? MetadataType.Void : MetadataType.Boolean):
                    if (target!.Length > output.Length)
                    {
                        if (method.Name == "CopyTo") throw new ArgumentException("Destination is too short.", "destination");
                        result = false;
                        return true;
                    }
                    for (int i = 0; i < target.Length; i++)
                    {
                        vm.Tick();
                        output.Address(vm, i).Value = target[i];
                    }
                    if (method.Name == "TryCopyTo") result = true;
                    return true;
                case "get_Length" when args.Length == 0: result = target!.Length; return true;
                case "get_Chars" when args is [int index]: result = target![index]; return true;
                case "ToString" when args.Length == 0: result = target; return true;
                case "op_Equality" when args.Length == 2: result = (string?)args[0] == (string?)args[1]; return true;
                case "op_Inequality" when args.Length == 2: result = (string?)args[0] != (string?)args[1]; return true;
                case "Equals" when method.HasThis && ValidScalarSignature(method) &&
                    method.FullName == "System.Boolean System.String::Equals(System.Object)":
                    result = target!.Equals(args[0]); return true;
                case "Join" or "Concat": return TryStringJoin(vm, method, args, out result);
                case "Substring" when args is [int start]: result = target!.Substring(start); return true;
                case "Substring" when args is [int start, int count]: result = target!.Substring(start, count); return true;
                case "Insert" when method.HasThis && ValidScalarSignature(method) &&
                    method.FullName == "System.String System.String::Insert(System.Int32,System.String)":
                    var addition = (string?)args[1] ?? throw new ArgumentNullException("value");
                    int insertion = (int)args[0]!;
                    if ((uint)insertion <= (uint)target!.Length && target.Length > MaxCollectionLength - addition.Length)
                    {
                        throw new VmLimitException("Inserted string exceeds the mod size limit.");
                    }

                    result = target.Insert(insertion, addition); return true;
                case "ToUpperInvariant" when args.Length == 0: result = target!.ToUpperInvariant(); return true;
                case "ToLowerInvariant" when args.Length == 0: result = target!.ToLowerInvariant(); return true;
                case "ToUpperOrdinal" or "ToLowerOrdinal" when method.HasThis && args.Length == 0 &&
                    ValidScalarSignature(method) && method.ReturnType.MetadataType == MetadataType.String:
                    result = OrdinalCase(vm, target!, method.Name == "ToUpperOrdinal"); return true;
                case "Replace" when method.HasThis && ValidScalarSignature(method) && method.FullName is
                    "System.String System.String::Replace(System.String,System.String)" or
                    "System.String System.String::Replace(System.String,System.String,System.StringComparison)":
                    var oldText = (string?)args[0] ?? throw new ArgumentNullException("oldValue");
                    PortableHostGuards.ThrowIfNullOrEmpty(oldText, "oldValue");
                    var replacement = (string?)args[1];
                    var mode = args.Length == 3 ? (StringComparison)(int)args[2]! : StringComparison.Ordinal;
                    if (vm.Profile.InvariantGlobalization)
                    {
                        mode = InvariantComparison(mode);
                    }

                    var culture = mode is StringComparison.CurrentCulture or StringComparison.CurrentCultureIgnoreCase ?
                                            vm.Profile.CurrentCulture : CultureInfo.InvariantCulture;
                    var options = mode switch
                    {
                        StringComparison.Ordinal => CompareOptions.Ordinal,
                        StringComparison.OrdinalIgnoreCase => CompareOptions.OrdinalIgnoreCase,
                        StringComparison.CurrentCulture or StringComparison.InvariantCulture => CompareOptions.None,
                        StringComparison.CurrentCultureIgnoreCase or StringComparison.InvariantCultureIgnoreCase => CompareOptions.IgnoreCase,
                        _ => throw new ArgumentException("Invalid string comparison.", "comparisonType")
                    };
#if NETSTANDARD2_0
                    result = PortableCollation.Replace(target!, oldText, replacement, culture.CompareInfo, options, MaxCollectionLength, vm.Tick,
                        static () => new VmLimitException("Replacement string exceeds the mod size limit."));
#else
                    // This upper bound avoids a counting pass for ordinary strings. Cultural matches can
                    // occupy a different number of UTF-16 code units from the search term.
                    if ((long)target!.Length * (1L + (replacement?.Length ?? 0)) > MaxCollectionLength)
                    {
                        long total = target.Length;
                        var tail = target.AsSpan();
                        while (!tail.IsEmpty)
                        {
                            int index = culture.CompareInfo.IndexOf(tail, oldText, options, out int matched);
                            if (index < 0 || matched == 0)
                            {
                                break;
                            }

                            vm.Tick();
                            total += (replacement?.Length ?? 0) - matched;
                            if (total > MaxCollectionLength)
                            {
                                throw new VmLimitException("Replacement string exceeds the mod size limit.");
                            }

                            tail = tail[(index + matched)..];
                        }
                    }
                    result = options is CompareOptions.Ordinal or CompareOptions.OrdinalIgnoreCase ?
                        target.Replace(oldText, replacement, mode) : target.Replace(oldText, replacement, options == CompareOptions.IgnoreCase, culture);
#endif
                    return true;
                case "Replace" when args is [char oldChar, char newChar]: result = target!.Replace(oldChar, newChar); return true;
                default: return false;
            }
        }

        // Type names in a MemberRef are insufficient on their own. Core types and their
        // reference-assembly facades may use the same signatures across target frameworks.
        internal static bool ScalarPlatformType(TypeReference type)
        {
            if (type.GetElementType() is { FullName: BigIntegerName } integer)
            {
                return IsBigIntegerType(integer);
            }

            var scope = PackageAssemblies.Scope(type);
            return scope.Name is "mscorlib" or "netstandard" or "System.Private.CoreLib" or "System.Runtime" or "System"
                or "System.Runtime.Extensions" or "System.Memory" or "System.Numerics" or "System.Numerics.Vectors"
                or "System.Text.Encoding" or "System.Text.Encoding.Extensions" or "System.Globalization" or "System.IO"
                && PackageAssemblies.IsFramework(scope);
        }

        private static bool ValidScalarSignature(MethodReference method) =>
            method.CallingConvention == MethodCallingConvention.Default && !method.ExplicitThis &&
            !method.HasGenericParameters && method is not MethodSpecification && method.DeclaringType is not TypeSpecification &&
            ScalarPlatformType(method.DeclaringType) && ScalarPlatformType(method.ReturnType) &&
            method.Parameters.All(p => ScalarPlatformType(p.ParameterType));
    }
}
