using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal static bool IsArrayDataReferenceApi(MethodReference method)
        {
            if (method.Name != "GetArrayDataReference" || method.DeclaringType.FullName != "System.Runtime.InteropServices.MemoryMarshal" ||
                ManagedBcl.FrameworkTypeDefinition(method.DeclaringType) == null || method.HasThis || method.ExplicitThis || method.Parameters.Count != 1 ||
                method.ReturnType is not ByReferenceType result)
            {
                return false;
            }

            var parameter = method.Parameters[0].ParameterType;
            if (method is GenericInstanceMethod generic)
            {
                return generic.CallingConvention == MethodCallingConvention.Generic && generic.GenericArguments.Count == 1 &&
                    generic.ElementMethod.GenericParameters.Count == 1 && parameter is ArrayType { IsVector: true } array &&
                    IsMethodElement(array.ElementType, generic) && IsMethodElement(result.ElementType, generic);
            }
            return method.CallingConvention == MethodCallingConvention.Default && !method.HasGenericParameters &&
                parameter.FullName == "System.Array" && ManagedBcl.FrameworkTypeDefinition(parameter) != null &&
                result.ElementType.MetadataType == MetadataType.Byte && ManagedBcl.FrameworkTypeDefinition(result.ElementType) != null;

            static bool IsMethodElement(TypeReference type, GenericInstanceMethod method) =>
                type is GenericParameter { Type: GenericParameterType.Method, Position: 0 } argument &&
                argument.Owner == method.ElementMethod;
        }

        private VmReference ArrayDataReference(MethodReference method, GenericContext bindings, object? value)
        {
            if (value == null) throw new NullReferenceException();
            var storage = value switch
            {
                Array vector => vector,
                GuestRectangularArray matrix when method is not GenericInstanceMethod => matrix.Storage,
                _ => throw new ArrayTypeMismatchException()
            };
            var actual = ManagedBcl.MemoryArrayElement(this, method.Module, storage) ?? throw new VmFaultException("Array has no guest element type.");
            var view = ResolveType(((ByReferenceType)method.ReturnType).ElementType, bindings);
            var data = new ArrayData(this, storage, actual);
            return data.Address(view, 0, 0);
        }
    }

    // Keep the original managed array and its element type even when System.Array exposes a ref byte.
    // Reference slots can be recovered at element boundaries without encoding any GC reference as bytes.
    internal sealed class ArrayDataReference(Func<object?> read, Action<object?> write, TypeReference type, Array owner,
        object location, Func<VmPointer> pointer, ArrayData data, int index, int displacement) : VmReference(read, write, type, owner, location, pointer)
    {
        internal ArrayData Data => data;
        internal int Index => index;
        internal int Displacement => displacement;
    }

    internal sealed class ArrayData(ManagedVm vm, Array storage, TypeReference element)
    {
        private bool SameElementStorage(TypeReference view) => ManagedVm.TypeKey(view) == ManagedVm.TypeKey(element) ||
            !element.IsValueType && !view.IsValueType && vm.IsGuestAssignable(element, view);

        internal VmReference Advance(ArrayDataReference source, TypeReference view, int count)
        {
            if (count == 0) return source;
            if (source.Displacement == 0 && SameElementStorage(view))
            {
                return Address(view, checked(source.Index + count), 0);
            }
            return AdvanceBytes(source, view, (long)count * vm.SizeOf(view));
        }

        internal VmReference AdvanceBytes(ArrayDataReference source, TypeReference view, long bytes)
        {
            int stride = vm.SizeOf(element);
            long offset = checked((long)source.Index * stride + source.Displacement + bytes);
            if ((ulong)offset > (ulong)((long)storage.Length * stride))
                throw new VmFaultException("Reference is outside the guest array.");
            return Address(view, (int)(offset / stride), (int)(offset % stride));
        }

        internal VmReference Address(TypeReference view, int index, int displacement)
        {
            if ((uint)index > (uint)storage.Length || index == storage.Length && displacement != 0)
                throw new VmFaultException("Reference is outside the guest array.");
            bool direct = displacement == 0 && SameElementStorage(view);

            VmPointer Pointer()
            {
                if (ManagedBcl.ContainsSpanReferences(vm, element, 0) || ManagedBcl.ContainsSpanReferences(vm, view, 0))
                {
                    throw new VmFaultException("Reference-containing array storage has no transferable bytes.");
                }
                return vm.ArrayPointer(storage, element, index).Add(displacement);
            }
            object? Read() => direct ? storage.GetValue(index) : vm.MemoryAddress(Pointer(), view).Value;
            void Write(object? value)
            {
                if (direct)
                {
                    if (!element.IsValueType && value != null && !vm.IsInstance(value, element, GenericContext.Empty))
                    {
                        throw new ArrayTypeMismatchException();
                    }
                    var converted = vm.ConvertValue(vm.PublishString(value), element, GenericContext.Empty);
                    storage.SetValue(element.IsValueType ? vm.Copy(converted) : converted, index);
                }
                else
                {
                    vm.MemoryAddress(Pointer(), view).Value = value;
                }
            }
            // Ordinary ldelema locations use the element index. For a point inside an element
            // use its byte offset, like the VM's other byte-oriented references.
            object location = displacement == 0 ? (object)index : (long)index * vm.SizeOf(element) + displacement;
            return new ArrayDataReference(Read, Write, view, storage, location, Pointer, this, index, displacement);
        }
    }
}
