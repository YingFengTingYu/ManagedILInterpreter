using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private readonly record struct TupleStorageField(TypeReference Type, int Offset, int Size);

        private sealed record TupleStorageLayout(int Size, int Alignment, bool ContainsReferences, TupleStorageField[] Fields);

        private readonly record struct NullableLayout(TypeReference Element, int ValueOffset, int HasValueOffset, int Size, int Alignment);

        private readonly record struct AutoLayoutField(int Size, int Alignment, bool IsScalar, bool IsObjectReference);

        // Some 32-bit players align auto-layout values containing Int64 to eight
        // bytes (Wasm32); others round to pointer size (Windows x86).
        private static readonly bool AlignWideAutoFields = IntPtr.Size == 4 && Unsafe.SizeOf<(byte, long, byte)>() == 16;

        private readonly AssemblyTypeCache<(string Type, bool Transferable), TupleStorageLayout> tupleLayouts = new();

        private TupleStorageLayout? ManagedTupleLayout(TypeReference type, int depth = 0, bool transferable = false)
        {
            if (!ManagedBcl.IsValueTuple(type))
            {
                return null;
            }
            if (depth > 64)
            {
                throw new VmFaultException("Invalid nested value-type layout.");
            }
            if (type.ContainsGenericParameter)
            {
                throw new VmFaultException($"Open tuple '{type}' has no managed storage layout.");
            }

            // A cached root layout may have a deep member path of its own. Check
            // nested uses anew so that they obey the caller's remaining depth limit.
            var key = depth == 0 ? TypeKey(type) : null;
            var layouts = key == null ? null : tupleLayouts.For(type);
            if (layouts != null && layouts.TryGetValue((key!, transferable), out var cached))
            {
                return cached;
            }

            var layout = BuildTupleLayout(type, ManagedBcl.TupleFields(type)!, depth, transferable);
            if (layouts != null)
            {
                layouts[(key!, transferable)] = layout;
            }
            return layout;
        }

        private TupleStorageLayout BuildTupleLayout(TypeReference type, TypeReference[] fields, int depth, bool transferable)
        {
            bool containsReferences = false;
            var members = new AutoLayoutField[fields.Length];
            var storage = new TupleStorageField[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                bool references = ManagedBcl.ContainsReferences(this, field, depth + 1);
                if (transferable && references)
                {
                    throw new VmFaultException($"Cannot transfer bytes from tuple '{type}' containing managed references.");
                }

                var layout = Layout(field, depth + 1, transferable: transferable);
                containsReferences |= references;
                members[i] = AutoField(field, layout);
                storage[i] = new(field, 0, layout.Size);
            }

            // The empty tuple has a one-byte extent. ValueTuple<T> is sequential
            // unless its single field carries GC references. Arity 2–8 is auto.
            if (fields.Length == 0)
            {
                return new(1, 1, false, storage);
            }
            if (fields.Length == 1 && !containsReferences)
            {
                return new(Align(members[0].Size, members[0].Alignment), members[0].Alignment, false, storage);
            }

            var (size, alignment) = PlaceAutoFields(members, containsReferences, (index, offset) =>
                storage[index] = storage[index] with { Offset = offset });
            return new(size, alignment, containsReferences, storage);
        }

        private AutoLayoutField AutoField(TypeReference type, (int Size, int Alignment) layout)
        {
            bool isAddress = type is ByReferenceType or PointerType or FunctionPointerType;
            bool isObject = !isAddress && !type.IsValueType;
            bool isScalar = isObject || isAddress || type.IsPrimitive ||
                type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr ||
                (FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type))?.IsEnum == true;
            return new(layout.Size, layout.Alignment, isScalar, isObject);
        }

        private NullableLayout? NullableStorageLayout(TypeReference type, int depth = 0, bool transferable = false)
        {
            if (NullableElement(type) is not { } element)
            {
                return null;
            }
            if (transferable && ManagedBcl.ContainsReferences(this, element, depth + 1))
            {
                throw new VmFaultException($"Cannot transfer bytes from nullable '{type}' containing managed references.");
            }

            // Nullable<T> stores a Boolean flag before its aligned value.
            var member = Layout(element, depth + 1, transferable: transferable);
            int offset = Align(1, member.Alignment);
            return new(element, offset, 0, Align(checked(offset + member.Size), member.Alignment), member.Alignment);
        }

        private static (int Size, int Alignment) PlaceAutoFields(IReadOnlyList<AutoLayoutField> fields, bool containsReferences,
            Action<int, int>? place = null)
        {
            int end = 0, alignment = 1;
            var architecture = RuntimeInformation.ProcessArchitecture;
            bool requiresAlign8 = false;
            // CoreCLR groups the scalar fields by decreasing size. Direct GC
            // references precede the other fields in the pointer-sized bucket.
            // Embedded values come last, in field declaration order.
            foreach (int index in Enumerable.Range(0, fields.Count)
                .OrderByDescending(i => fields[i].IsScalar ? fields[i].Size : 0)
                .ThenByDescending(i => fields[i].IsObjectReference))
            {
                var field = fields[index];
                int memberAlignment = field.IsScalar && architecture == Architecture.X86 && !PortableHostPlatform.IsWindows()
                    ? Math.Min(field.Alignment, IntPtr.Size)
                    : field.Alignment;
                end = Align(end, memberAlignment);
                place?.Invoke(index, end);
                end = checked(end + field.Size);
                alignment = Math.Max(alignment, field.IsScalar ? IntPtr.Size : memberAlignment);
                requiresAlign8 |= AlignWideAutoFields && memberAlignment >= 8;
            }

            // CLR small values round up to the next power of two. Larger values
            // use pointer alignment for GC slots or the alignment required by the fields.
            if (requiresAlign8)
            {
                alignment = 8;
            }
            else if (end <= IntPtr.Size)
            {
                alignment = 1;
                while (alignment < end)
                {
                    alignment *= 2;
                }
            }
            else if (containsReferences)
            {
                alignment = IntPtr.Size;
            }

            return (Math.Max(1, Align(end, alignment)), alignment);
        }
    }
}
