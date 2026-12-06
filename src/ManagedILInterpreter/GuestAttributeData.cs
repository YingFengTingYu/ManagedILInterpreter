using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record BclAttributeData(CustomAttribute Attribute);
        private sealed record BclAttributeArgument(CustomAttributeArgument Argument);
        private sealed record BclNamedArgument(CustomAttribute Attribute, CustomAttributeNamedArgument Argument, bool Field);
        private sealed record MetadataList(TypeReference Type, object?[] Items) : IFrameworkValue;

        private static bool AttributeDataOperation(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (target is MetadataList list)
            {
                switch (site.Name)
                {
                    case "get_Count": result = list.Items.Length; return true;
                    case "get_Item" when args is [int index]:
                        if ((uint)index >= (uint)list.Items.Length)
                        {
                            throw new ArgumentOutOfRangeException("index");
                        }

                        result = list.Items[index]; return true;
                    case "get_IsReadOnly": result = true; return true;
                    case "GetEnumerator":
                        result = new BclIterator(site.ReturnType, list.Items.Length, i => list.Items[i], () => { }); return true;
                    case "Add" or "set_Item" or "Clear" or "Insert" or "RemoveAt" or "Remove": throw new NotSupportedException();
                    default: return false;
                }
            }
            if (target is BclAttributeData data && site.DeclaringType.FullName == "System.Reflection.CustomAttributeData")
            {
                var attr = data.Attribute;
                switch (site.Name)
                {
                    case "get_AttributeType": result = new BclType(attr.AttributeType); return true;
                    case "get_Constructor" when vm.MetadataMethod(attr.Constructor, GenericContext.Empty) is { } constructor:
                        result = new BclMethod(constructor.Method, constructor.Type, constructor.Type);
                        return true;
                    case "get_Constructor" when PackageAssemblies.IsFramework(PackageAssemblies.Scope(attr.AttributeType)):
                        result = new MappedMethod(attr.Constructor, attr.AttributeType, IsVirtual: false);
                        return true;
                    case "get_ConstructorArguments":
                        result = new MetadataList(site.ReturnType, attr.ConstructorArguments.Select(a => (object?)TypedAttribute(a)).ToArray()); return true;
                    case "get_NamedArguments":
                        result = new MetadataList(site.ReturnType, attr.Fields.Select(a => (object?)new BclNamedArgument(attr, a, true))
                            .Concat(attr.Properties.Select(a => new BclNamedArgument(attr, a, false))).ToArray()); return true;
                    default: return false;
                }
            }
            if (target is BclAttributeArgument arg && site.DeclaringType.FullName == "System.Reflection.CustomAttributeTypedArgument")
            {
                switch (site.Name)
                {
                    case "get_ArgumentType": result = new BclType(arg.Argument.Type); return true;
                    case "get_Value":
                        if (arg.Argument.Value is CustomAttributeArgument[] elements)
                        {
                            var listType = new GenericInstanceType(new TypeReference("System.Collections.Generic", "IList`1",
                                site.Module, site.Module.TypeSystem.CoreLibrary));
                            listType.GenericArguments.Add(site.DeclaringType);
                            result = new MetadataList(listType, elements.Select(a => (object?)TypedAttribute(a)).ToArray());
                        }
                        else
                        {
                            result = arg.Argument.Value is TypeReference t ? new BclType(t) : arg.Argument.Value;
                        }

                        return true;
                    default: return false;
                }
            }
            if (target is BclNamedArgument named && site.DeclaringType.FullName == "System.Reflection.CustomAttributeNamedArgument")
            {
                switch (site.Name)
                {
                    case "get_IsField": result = named.Field; return true;
                    case "get_MemberName": result = named.Argument.Name; return true;
                    case "get_TypedValue": result = TypedAttribute(named.Argument.Argument); return true;
                    case "get_MemberInfo": result = AttributeNamedMember(vm, named.Attribute, named.Argument, named.Field); return true;
                }
            }
            return false;
        }

        private static BclAttributeArgument TypedAttribute(CustomAttributeArgument argument) =>
            new(argument.Value is CustomAttributeArgument boxed ? boxed : argument);
    }
}
