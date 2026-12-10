using System.Runtime.CompilerServices;
using Mono.Cecil;
using BlobReader = System.Reflection.Metadata.BlobReader;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private sealed record AttributeSource(ModuleDefinition Module, int Constructor);
    private readonly ConditionalWeakTable<byte[], AttributeSource> attributeSources = new();

    private unsafe void CreateAttribute(MethodDefinition method, object?[] args)
    {
        var module = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
        var cursor = (VmReference)args[3]!;
        if (cursor.Value is not VmPointer { Owner: byte[] blob } start || args[4] is not VmPointer end ||
            !start.SameRegion(end) || start.Offset != 0 || end.Offset != blob.Length ||
            !attributeSources.TryGetValue(blob, out var source) || source.Module != module ||
            module.LookupToken(source.Constructor) is not MethodReference { Name: ".ctor" } ctor)
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "unknown custom attribute blob or constructor");

        var owner = Vm.ResolveType(ctor.DeclaringType, GenericContext.Empty);
        var parameters = new object?[ctor.Parameters.Count];
        int namedCount, used;
        fixed (byte* bytes = blob)
        {
            var reader = new BlobReader(bytes, blob.Length);
            if (reader.ReadUInt16() != 1) throw new BadImageFormatException("Invalid custom attribute prolog.");
            for (int i = 0; i < parameters.Length; i++)
            {
                var type = Vm.ResolveType(ctor.Parameters[i].ParameterType, GenericContext.For(owner));
                parameters[i] = AttributeValue(method, module, type, ref reader);
            }
            namedCount = reader.ReadUInt16();
            used = reader.Offset;
        }
        var instance = Vm.NewObject(ctor, GenericContext.Empty, parameters);
        cursor.Value = start.Add(used);
        ((VmReference)args[5]!).Value = namedCount;
        ((VmReference)Field(args[6], "_ptr")!).Value = instance;
    }

    private unsafe void ReadNamedAttribute(MethodDefinition method, object?[] args)
    {
        var module = (ModuleDefinition)((VmPointer)Field(args[0], "_module")!).Owner;
        var cursor = (VmReference)args[1]!;
        if (cursor.Value is not VmPointer { Owner: byte[] blob } start || args[2] is not VmPointer end ||
            !start.SameRegion(end) || start.Offset < 0 || start.Offset >= end.Offset || end.Offset != blob.Length ||
            !attributeSources.TryGetValue(blob, out var source) || source.Module != module)
            throw new BadImageFormatException("Invalid named attribute argument cursor.");
        fixed (byte* bytes = blob)
        {
            var reader = new BlobReader(bytes, blob.Length) { Offset = checked((int)start.Offset) };
            byte kind = reader.ReadByte();
            if (kind is not (0x53 or 0x54)) throw new BadImageFormatException("Invalid named attribute argument kind.");
            var type = AttributeSerializedType(method, module, ref reader);
            string name = reader.ReadSerializedString() ?? throw new BadImageFormatException("Null attribute member name.");
            var value = AttributeValue(method, module, type, ref reader);
            cursor.Value = start.Add(reader.Offset - start.Offset);
            ((VmReference)Field(args[3], "_ptr")!).Value = name;
            ((VmReference)args[4]!).Value = kind == 0x54 ? 1 : 0;
            ((VmReference)Field(args[5], "_ptr")!).Value = RuntimeType(type);
            ((VmReference)Field(args[6], "_ptr")!).Value = type.IsValueType ? Vm.Box(value, type) : value;
        }
    }

    private TypeReference AttributeSerializedType(MethodDefinition method, ModuleDefinition module, ref BlobReader reader, int depth = 0)
    {
        if (depth > 1) throw new BadImageFormatException("Nested arrays in an attribute type.");
        var types = method.Module.TypeSystem;
        var tag = reader.ReadByte();
        return tag switch
        {
            0x02 => types.Boolean, 0x03 => types.Char,
            0x04 => types.SByte, 0x05 => types.Byte,
            0x06 => types.Int16, 0x07 => types.UInt16,
            0x08 => types.Int32, 0x09 => types.UInt32,
            0x0A => types.Int64, 0x0B => types.UInt64,
            0x0C => types.Single, 0x0D => types.Double,
            0x0E => types.String, 0x51 => types.Object,
            0x1D => new ArrayType(AttributeSerializedType(method, module, ref reader, depth + 1)),
            0x50 => Vm.Assemblies.CoreType("System.Type"),
            0x55 when ResolveAttributeType(module, reader.ReadSerializedString()) is GuestObject enumeration &&
                Field(enumeration, "m_handle") is VmPointer { Owner: TypeDefinition { IsEnum: true } enumType } => enumType,
            _ => throw new BadImageFormatException($"Invalid attribute value type 0x{tag:X}.")
        };
    }

    private object? AttributeValue(MethodDefinition method, ModuleDefinition module, TypeReference type, ref BlobReader reader, int depth = 0)
    {
        Vm.Tick();
        if (depth > 4) throw new BadImageFormatException("Attribute value is nested too deeply.");
        if (type is ArrayType array)
        {
            int count = reader.ReadInt32();
            if (count == -1) return null;
            if ((uint)count > (uint)reader.RemainingBytes) throw new BadImageFormatException("Invalid attribute array count.");
            var items = Vm.NewArray(array.ElementType, GenericContext.Empty, count);
            for (int i = 0; i < count; i++)
                items.SetValue(AttributeValue(method, module, array.ElementType, ref reader, depth + 1), i);
            return items;
        }
        if (type.MetadataType == MetadataType.Object)
        {
            var valueType = AttributeSerializedType(method, module, ref reader);
            var value = AttributeValue(method, module, valueType, ref reader, depth + 1);
            return valueType.IsValueType ? Vm.Box(value, valueType) : value;
        }
        if (!type.IsPrimitive && type.IsValueType && Vm.FindGuestType(type) is { IsEnum: true } enumeration)
        {
            var underlying = enumeration.Fields.Single(f => f.Name == "value__").FieldType;
            return Vm.ConvertValue(AttributeValue(method, module, underlying, ref reader, depth + 1), type, GenericContext.Empty);
        }
        return type.MetadataType switch
        {
            MetadataType.Boolean => reader.ReadBoolean(),
            MetadataType.Byte => reader.ReadByte(),
            MetadataType.SByte => reader.ReadSByte(),
            MetadataType.Int16 => reader.ReadInt16(),
            MetadataType.UInt16 => reader.ReadUInt16(),
            MetadataType.Char => reader.ReadChar(),
            MetadataType.Int32 => reader.ReadInt32(),
            MetadataType.UInt32 => reader.ReadUInt32(),
            MetadataType.Int64 => reader.ReadInt64(),
            MetadataType.UInt64 => reader.ReadUInt64(),
            MetadataType.Single => reader.ReadSingle(),
            MetadataType.Double => reader.ReadDouble(),
            MetadataType.String => reader.ReadSerializedString(),
            _ when ManagedVm.TypeKey(type) == ManagedVm.TypeKey(Vm.Assemblies.CoreType("System.Type")) =>
                ResolveAttributeType(module, reader.ReadSerializedString()),
            _ => throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"attribute parameter {type.FullName}")
        };
    }

    private object? ResolveAttributeType(ModuleDefinition module, string? name)
    {
        if (name == null) return null;
        var resolver = Vm.Assemblies.CoreType("System.Reflection.TypeNameResolver").Methods.Single(m =>
            m.IsStatic && m.Name == "GetTypeReferencedByCustomAttribute");
        return Vm.Call(resolver, GenericContext.Empty, null, [name, ModuleFor(module)]);
    }

    private unsafe int ParseAttributeUsage(object?[] args)
    {
        int length = (int)args[1]!;
        if (length < 8 || length > ManagedVm.MaxBlockBytes) return 0;
        Vm.ChargeBlock(length);
        var blob = new byte[length];
        Vm.AsPointer(args[0]).Access(blob, false);
        fixed (byte* data = blob)
        {
            var reader = new BlobReader(data, length);
            if (reader.ReadUInt16() != 1) return 0;
            int targets = reader.ReadInt32();
            int named = reader.ReadUInt16();
            bool multiple = false, inherited = true;
            try
            {
                for (int i = 0; i < named; i++)
                {
                    if (reader.ReadByte() != 0x54 || reader.ReadByte() != 2) return 0;
                    switch (reader.ReadSerializedString())
                    {
                        case "AllowMultiple": multiple = reader.ReadBoolean(); break;
                        case "Inherited": inherited = reader.ReadBoolean(); break;
                        default: return 0;
                    }
                }
                if (reader.RemainingBytes != 0) return 0;
            }
            catch (BadImageFormatException) { return 0; }
            ((VmReference)args[2]!).Value = targets;
            ((VmReference)args[3]!).Value = multiple ? 1 : 0;
            ((VmReference)args[4]!).Value = inherited ? 1 : 0;
            return 1;
        }
    }
}
