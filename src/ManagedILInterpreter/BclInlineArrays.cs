using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsInlineIntrinsic(MethodReference method)
        {
            if (method is not GenericInstanceMethod generic || method.HasThis || method.ExplicitThis ||
                (method.CallingConvention & ~MethodCallingConvention.Generic) != MethodCallingConvention.Default ||
                !PackageAssemblies.IsFramework(PackageAssemblies.Scope(method.DeclaringType)))
            {
                return false;
            }

            var arguments = generic.GenericArguments;
            if (generic.ElementMethod.GenericParameters.Count != arguments.Count)
            {
                return false;
            }

            bool Parameter(TypeReference type, int position) =>
                            type is GenericParameter { Type: GenericParameterType.Method } p
                                ? p.Position == position : Matches(type, arguments[position]);
            bool Ref(TypeReference type, int position) => type is ByReferenceType b && Parameter(b.ElementType, position);
            var parameters = method.Parameters;
            if (method.DeclaringType.FullName == "System.Runtime.CompilerServices.Unsafe")
            {
                return method.Name switch
                {
                    "As" => arguments.Count == 2 && parameters.Count == 1 && Ref(parameters[0].ParameterType, 0) && Ref(method.ReturnType, 1),
                    "Add" or "Subtract" => arguments.Count == 1 && parameters.Count == 2 && Ref(parameters[0].ParameterType, 0) &&
                        parameters[1].ParameterType.MetadataType is (MetadataType.Int32 or MetadataType.IntPtr or MetadataType.UIntPtr) &&
                        ScalarPlatformType(parameters[1].ParameterType) && Ref(method.ReturnType, 0),
                    "BitCast" => arguments.Count == 2 && parameters.Count == 1 && Parameter(parameters[0].ParameterType, 0) &&
                        Parameter(method.ReturnType, 1) && IsSpanType(arguments[0]) && IsSpanType(arguments[1]) &&
                        OpenName(arguments[0]) == OpenName(arguments[1]),
                    "AsRef" => arguments.Count == 1 && parameters.Count == 1 && Ref(parameters[0].ParameterType, 0) && Ref(method.ReturnType, 0),
                    "AsPointer" => arguments.Count == 1 && parameters.Count == 1 && Ref(parameters[0].ParameterType, 0) &&
                        method.ReturnType is PointerType { ElementType.MetadataType: MetadataType.Void },
                    "IsNullRef" => arguments.Count == 1 && parameters.Count == 1 && Ref(parameters[0].ParameterType, 0) &&
                        method.ReturnType.MetadataType == MetadataType.Boolean,
                    "AreSame" => arguments.Count == 1 && parameters.Count == 2 && Ref(parameters[0].ParameterType, 0) &&
                        Ref(parameters[1].ParameterType, 0) && method.ReturnType.MetadataType == MetadataType.Boolean,
                    "ByteOffset" => arguments.Count == 1 && parameters.Count == 2 && Ref(parameters[0].ParameterType, 0) &&
                        Ref(parameters[1].ParameterType, 0) && method.ReturnType.MetadataType == MetadataType.IntPtr,
                    "SizeOf" => arguments.Count == 1 && parameters.Count == 0 && method.ReturnType.MetadataType == MetadataType.Int32,
                    _ => false
                };
            }
            return method.DeclaringType.FullName == "System.Runtime.InteropServices.MemoryMarshal" &&
                arguments.Count == 1 && parameters.Count == 2 && Ref(parameters[0].ParameterType, 0) &&
                parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                method.ReturnType is GenericInstanceType { GenericArguments.Count: 1 } output && IsSpanType(output) &&
                Parameter(output.GenericArguments[0], 0) &&
                (method.Name, OpenName(output)) is ("CreateSpan", SpanName) or ("CreateReadOnlySpan", ReadOnlySpanName);
        }

        private static bool TryInlineIntrinsic(ManagedVm vm, MethodReference method, object?[] args, out object? result)
        {
            result = null;
            if (!IsInlineIntrinsic(method))
            {
                return false;
            }

            var generic = (GenericInstanceMethod)method;
            var first = generic.GenericArguments[0];
            if (method.Name == "SizeOf")
            {
                result = vm.SizeOf(first);
                return true;
            }
            if (method.Name == "BitCast")
            {
                result = BitCastSpan(vm, first, (GenericInstanceType)generic.GenericArguments[1], args[0]);
                return true;
            }
            VmReference? Address(object? value) => value switch
            {
                null => null,
                VmReference { ElementType: { } actual } slot when Matches(first, actual) => slot,
                _ => throw new VmFaultException("Expected a matching typed guest byref for Unsafe.")
            };
            var slot = Address(args[0]);
            if (method.Name == "AsPointer")
            {
                result = slot == null ? (nint)0 : vm.AsPointer(slot);
                return true;
            }
            if (method.Name == "IsNullRef")
            {
                result = slot == null;
                return true;
            }
            if (method.Name == "AreSame")
            {
                var other = Address(args[1]);
                result = slot == null || other == null ? slot == other : slot.SameLocation(other) || vm.SameByteAddress(slot, other);
                return true;
            }
            if (method.Name is "Add" or "Subtract")
            {
                long offset = args[1] switch
                {
                    int amount => amount,
                    nint amount => amount,
                    nuint amount => checked((long)amount),
                    _ => throw new VmFaultException($"Expected an integer offset for Unsafe.{method.Name}.")
                };
                if (method.Name == "Subtract") offset = checked(-offset);
                result = offset == 0 ? slot : OffsetReference(vm, slot, first, offset);
                return true;
            }
            if (slot == null)
            {
                throw new VmFaultException("Expected a typed guest byref for an inline array intrinsic.");
            }
            if (method.Name == "ByteOffset")
            {
                if (args[1] is not VmReference { ElementType: { } otherType } other || !Matches(first, otherType))
                {
                    throw new VmFaultException("Expected matching typed guest addresses for Unsafe.ByteOffset.");
                }

                result = vm.ByteOffset(slot, other);
                return true;
            }
            if (method.Name == "AsRef")
            {
                // The compiler uses this when reading a readonly buffer. Keep the original capability.
                if (vm.InlineShape(first) == null)
                {
                    throw new VmFaultException("AsRef requires an inline array buffer.");
                }

                result = slot;
                return true;
            }
            if (method.Name == "As")
            {
                var destination = generic.GenericArguments[1];
                if (Matches(first, destination))
                {
                    result = slot;
                    return true;
                }
                if (slot is ArrayDataReference arrayData)
                {
                    result = arrayData.Data.Address(destination, arrayData.Index, arrayData.Displacement);
                    return true;
                }
                var shape = vm.InlineShape(first);
                if (shape != null && Matches(shape.Element, destination) && slot.Value is GuestObject instance && Matches(instance.Type, first))
                {
                    result = new VmInlineBuffer(vm, slot, shape).Address(0);
                }
                else if (first is ArrayType { IsVector: true } sourceArray && destination is ArrayType { IsVector: true } outputArray &&
                    IsTransferableValue(vm, sourceArray.ElementType) && IsTransferableValue(vm, outputArray.ElementType) &&
                    vm.MemorySize(sourceArray.ElementType) == vm.MemorySize(outputArray.ElementType))
                {
                    // Unsafe.As changes the type of the reference slot. The array retains its actual
                    // element type, so ldelema must still check that type before exposing an address.
                    object? Read() => slot.Value switch
                    {
                        null => null,
                        Array array when vm.ArrayElementType(array) != null => array,
                        _ => throw new VmFaultException("Expected a VM-tracked array.")
                    };
                    void Write(object? value)
                    {
                        if (slot.IsReadOnly)
                        {
                            throw new VmFaultException("Cannot replace a read-only array reference.");
                        }

                        if (value != null && !vm.IsInstance(value, first, GenericContext.Empty))
                        {
                            throw new ArrayTypeMismatchException();
                        }

                        slot.Value = value;
                    }
                    result = new VmReference(Read, Write, destination, slot.Owner, slot.Location, readOnly: slot.IsReadOnly);
                }
                else if (IsTransferableValue(vm, first) && IsTransferableValue(vm, destination) &&
                    vm.MemorySize(destination) <= vm.MemorySize(first))
                {
                    var pointer = vm.AsPointer(slot);
                    int sourceSize = vm.MemorySize(first);
                    if (vm.MemorySize(destination) < sourceSize && pointer.CanAccess(sourceSize))
                    {
                        pointer = pointer.Restrict(sourceSize);
                    }

                    result = vm.MemoryAddress(pointer, destination);
                }
                else
                {
                    throw new VmFaultException("Unsafe.As requires an inline array and its declared element type or matching transferable value layouts.");
                }

                return true;
            }
            if (slot.Owner is not VmInlineBuffer buffer || slot.Location is not int start || !Matches(first, buffer.Element))
            {
                throw new VmFaultException("Expected a bounded inline array element reference.");
            }

            int count = (int)args[1]!;
            if ((uint)count > (uint)(buffer.Length - start))
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (slot.IsReadOnly && method.Name == "CreateSpan")
            {
                throw new VmFaultException("Cannot create a writable span from a read-only inline array reference.");
            }

            result = new BclSpan((GenericInstanceType)method.ReturnType, buffer, start, count);
            return true;
        }

        private static VmReference OffsetReference(ManagedVm vm, VmReference? source, TypeReference element, long offset)
        {
            if (source == null)
            {
                throw new VmFaultException("An offset requires a bounded guest address.");
            }
            if (source is ArrayDataReference arrayData)
            {
                return arrayData.Data.Advance(arrayData, element, checked((int)offset));
            }
            if (source.Owner is VmInlineBuffer buffer && source.Location is int inlineIndex && Matches(element, buffer.Element))
            {
                return buffer.Address(checked((int)(inlineIndex + offset)), source.IsReadOnly, allowEnd: true);
            }
            if (source.Owner is Array array && source.Location is int index && vm.ArrayElementType(array) is { } actual &&
                ContainsSpanReferences(vm, actual, 0))
            {
                var address = new ArrayData(vm, array, actual).Address(element, checked((int)(index + offset)), 0);
                return source.IsReadOnly
                    ? new VmReference(() => CopyElement(vm, element, address.Value),
                        _ => throw new VmFaultException("Cannot write through a read-only guest address."),
                        element, address.Owner, address.Location, readOnly: true)
                    : address;
            }

            var pointer = vm.AsPointer(source).Add(checked(offset * vm.MemorySize(element)));
            pointer.CheckAddress();
            return vm.MemoryAddress(pointer, element);
        }

        private static BclSpan BitCastSpan(ManagedVm vm, TypeReference input, GenericInstanceType output, object? value)
        {
            if (value is not BclSpan source || !Matches(source.Type, input))
            {
                throw new VmFaultException("Expected a matching guest span for Unsafe.BitCast.");
            }

            var element = output.GenericArguments[0];
            if (Matches(source.Element, element) || source.Storage == null)
            {
                return source with { SpanType = output };
            }
            if (!IsTransferableValue(vm, source.Element) || !IsTransferableValue(vm, element))
            {
                throw new VmFaultException("Unsafe.BitCast cannot reinterpret span elements containing managed references.");
            }

            // BitCast copies the span descriptor, including its element count. Rebuild
            // the byte view without exposing data outside the original span.
            int stride = vm.MemorySize(element);
            long length = (long)source.Length * stride;
            if (length > (long)source.Length * vm.MemorySize(source.Element))
            {
                throw new VmFaultException("Unsafe.BitCast span exceeds the source byte region.");
            }
            var pointer = vm.AsPointer(source.Reference(vm)).Restrict(length);
            return new BclSpan(output, pointer, 0, source.Length, stride);
        }

        private static bool IsTransferableValue(ManagedVm vm, TypeReference type) =>
            type.IsValueType && type is not (ByReferenceType or PointerType or FunctionPointerType) && !ContainsReferences(vm, type, 0);
    }
}
