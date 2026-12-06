using System.Runtime.InteropServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal static bool IsLayoutAttributeGetter(MethodReference site) => site.HasThis && !site.HasGenericParameters &&
            site.FullName is "System.Runtime.InteropServices.LayoutKind System.Runtime.InteropServices.StructLayoutAttribute::get_Value()"
                or "System.Int32 System.Runtime.InteropServices.FieldOffsetAttribute::get_Value()";

        private static StructLayoutAttribute? GuestLayout(ManagedVm vm, TypeDefinition? type)
        {
            if (type is null || type.IsInterface)
            {
                return null;
            }

            return new StructLayoutAttribute(type.IsExplicitLayout ? LayoutKind.Explicit : type.IsSequentialLayout ? LayoutKind.Sequential : LayoutKind.Auto)
            {
                Pack = type.PackingSize > 0 ? type.PackingSize : vm.Profile.MonoCompatibility ? 8 : 0,
                Size = Math.Max(type.ClassSize, 0),
                CharSet = type.IsUnicodeClass ? CharSet.Unicode : type.IsAutoClass ? CharSet.Auto : CharSet.Ansi
            };
        }

        private static StructLayoutAttribute? LayoutAttributeForQuery(ManagedVm vm, object? provider, TypeReference? filter)
        {
            if (!vm.Profile.LayoutPseudoAttributes || filter == null || !ScalarPlatformType(filter) ||
                filter.FullName is not ("System.Runtime.InteropServices.StructLayoutAttribute" or "System.Attribute" or "System.Object") ||
                provider is not BclType viewed || viewed.Metadata is GenericParameter or TypeSpecification and not GenericInstanceType ||
                vm.FindGuestType(viewed.Metadata) is not { } type)
            {
                return null;
            }

            if (type.IsAutoLayout && type.IsAnsiClass && !type.HasLayoutInfo)
            {
                return null;
            }

            var layout = GuestLayout(vm, type);
            if (layout != null)
            {
                layout.Pack = Math.Max(0, (int)type.PackingSize);
            }

            return layout;
        }

        // FieldOffset is encoded in the FieldLayout table rather than as a CustomAttribute row.
        private static IEnumerable<CustomAttribute> DeclaredAttributes(Mono.Cecil.ICustomAttributeProvider provider, bool includeFieldOffset, bool includeMarshalAs)
        {
            foreach (var attribute in provider.CustomAttributes)
            {
                yield return attribute;
            }

            if (includeMarshalAs && MarshalAsAttributeFor(provider) is { } marshalAs)
            {
                yield return marshalAs;
            }

            if (includeFieldOffset && provider is FieldDefinition { HasLayoutInfo: true } field && field.DeclaringType.IsExplicitLayout)
            {
                var module = field.Module;
                var owner = new TypeReference("System.Runtime.InteropServices", "FieldOffsetAttribute", module, module.TypeSystem.CoreLibrary);
                var ctor = new MethodReference(".ctor", module.TypeSystem.Void, owner) { HasThis = true };
                ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                var synthetic = new CustomAttribute(ctor);
                synthetic.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.Int32, field.Offset));
                yield return synthetic;
            }
        }

        internal static bool LayoutAttributeField(FieldReference field, object? target, bool write, ref object? value)
        {
            if (target is not StructLayoutAttribute layout ||
                field.DeclaringType.FullName != "System.Runtime.InteropServices.StructLayoutAttribute" ||
                !PackageAssemblies.IsFramework(PackageAssemblies.Scope(field.DeclaringType)))
            {
                return false;
            }

            switch (field.FullName)
            {
                case "System.Int32 System.Runtime.InteropServices.StructLayoutAttribute::Pack":
                    if (write)
                    {
                        layout.Pack = (int)value!;
                    }
                    else
                    {
                        value = layout.Pack;
                    }

                    return true;
                case "System.Int32 System.Runtime.InteropServices.StructLayoutAttribute::Size":
                    if (write)
                    {
                        layout.Size = (int)value!;
                    }
                    else
                    {
                        value = layout.Size;
                    }

                    return true;
                case "System.Runtime.InteropServices.CharSet System.Runtime.InteropServices.StructLayoutAttribute::CharSet":
                    if (write)
                    {
                        layout.CharSet = (CharSet)(int)value!;
                    }
                    else
                    {
                        value = (int)layout.CharSet;
                    }

                    return true;
                default: return false;
            }
        }
    }
}
