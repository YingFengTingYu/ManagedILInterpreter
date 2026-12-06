using System.Reflection;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string ParameterInfoName = "System.Reflection.ParameterInfo";
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BclMethod, BclParameter> ReturnParameters = new();

        private sealed record BclParameter(BclMethod Method, int Position, BclProperty? Property = null)
        {
            internal ParameterDefinition? Parameter => Position < 0 ? null : Method.Metadata.Parameters[Position];
            internal Mono.Cecil.ICustomAttributeProvider Provider => Parameter is { } p ? p : Method.Metadata.MethodReturnType;
        }

        private static bool TryParameters(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (TryBody(vm, site, target, out result) || CustomModifiers(vm, site, target, out result)
                || TryEventOrHandle(vm, site, target, args, out result))
            {
                return true;
            }

            if (target is BclProperty property && site.Name == "GetIndexParameters" && site.DeclaringType.FullName == "System.Reflection.PropertyInfo")
            {
                var accessor = property.Getter ?? property.Setter!;
                var function = new BclMethod(accessor, property.DeclaringType, property.ReflectedType);
                var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, property.Metadata.Parameters.Count);
                for (int i = 0; i < array.Length; i++)
                {
                    array.SetValue(new BclParameter(function, i, property), i);
                }

                result = array; return true;
            }
            if (target is BclMethod method && site.DeclaringType.FullName is
                "System.Reflection.MethodBase" or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo")
            {
                if (site.Name == "get_ReturnParameter" || site.HasThis && ValidScalarSignature(site) &&
                    site.FullName == "System.Reflection.ICustomAttributeProvider System.Reflection.MethodInfo::get_ReturnTypeCustomAttributes()")
                {
                    result = ReturnParameters.GetValue(method, static owner => new BclParameter(owner, -1));
                    return true;
                }
                if (site.Name == "GetParameters")
                {
                    var array = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, method.Metadata.Parameters.Count);
                    for (int i = 0; i < array.Length; i++)
                    {
                        array.SetValue(new BclParameter(method, i), i);
                    }

                    result = array;
                    return true;
                }
            }
            if (site.DeclaringType.FullName != ParameterInfoName)
            {
                return false;
            }
            if (target is GuestObject subclass)
            {
                return TryGuestParameterInfo(vm, site, subclass, args, out result);
            }
            if (target is not BclParameter parameter) return false;

            var declaration = parameter.Method;
            var p = parameter.Parameter;
            var scope = GenericContext.For(declaration.DeclaringType) with { Methods = declaration.MethodArguments ?? [] };
            switch (site.Name)
            {
                case "get_Name": result = p?.Name ?? declaration.Metadata.MethodReturnType.Name; return true;
                case "get_Member": result = parameter.Property is { } indexed ? indexed : declaration; return true;
                case "get_MetadataToken":
                    result = FrameworkMetadataToken(p is null ? declaration.Metadata.MethodReturnType : p); return true;
                case "get_Position": result = parameter.Position; return true;
                case "get_Attributes": result = (int)(p?.Attributes ?? declaration.Metadata.MethodReturnType.Attributes); return true;
                case "get_ParameterType": result = new BclType(vm.ResolveType(p?.ParameterType ?? declaration.Metadata.ReturnType, scope)); return true;
                case "get_IsOptional": result = p?.IsOptional == true; return true;
                case "get_IsIn": result = p?.IsIn == true; return true;
                case "get_IsOut": result = p?.IsOut == true; return true;
                case "get_IsRetval": result = p?.IsReturnValue ?? declaration.Metadata.MethodReturnType.Attributes.HasFlag(Mono.Cecil.ParameterAttributes.Retval); return true;
                case "get_HasDefaultValue":
                case "get_RawDefaultValue":
                case "get_DefaultValue":
                    var value = p == null ? DBNull.Value : ParameterDefault(vm, p, scope, site.Name == "get_RawDefaultValue");
                    result = site.Name == "get_HasDefaultValue" ? value != DBNull.Value && value != Missing.Value : value;
                    return true;
                default: return false;
            }
        }

        private static bool TryGuestParameterInfo(ManagedVm vm, MethodReference site, GuestObject target,
            object?[] args, out object? result)
        {
            result = null;
            if (!site.HasThis || !ValidScalarSignature(site) || args.Length != 0 ||
                FrameworkTypeDefinition(site.DeclaringType) is not { } definition ||
                !vm.IsStrictSubclass(target.Type, site.DeclaringType) ||
                !definition.Methods.Any(method => method.Name == site.Name && (method.IsPublic || method.IsFamily) &&
                    vm.MatchesSignature(site, GenericContext.Empty, method, GenericContext.Empty)))
            {
                return false;
            }

            string? fieldName = site.Name switch
            {
                "get_Attributes" => "AttrsImpl",
                "get_Member" => "MemberImpl",
                "get_Name" => "NameImpl",
                "get_ParameterType" => "ClassImpl",
                "get_Position" => "PositionImpl",
                _ => null
            };
            if (fieldName != null)
            {
                result = ReadGuestParameterField(target, definition.Fields.Single(field => field.Name == fieldName));
                return true;
            }

            var flag = site.Name switch
            {
                "get_IsIn" => System.Reflection.ParameterAttributes.In,
                "get_IsLcid" => System.Reflection.ParameterAttributes.Lcid,
                "get_IsOptional" => System.Reflection.ParameterAttributes.Optional,
                "get_IsOut" => System.Reflection.ParameterAttributes.Out,
                "get_IsRetval" => System.Reflection.ParameterAttributes.Retval,
                _ => System.Reflection.ParameterAttributes.None
            };
            if (flag != System.Reflection.ParameterAttributes.None)
            {
                var getter = MemberSite(definition.Methods.Single(method => method.Name == "get_Attributes"), site.DeclaringType);
                var attributes = (int)vm.Call(getter, GenericContext.Empty, target, [], virtualCall: true)!;
                result = (attributes & (int)flag) != 0;
                return true;
            }

            switch (site.Name)
            {
                case ".ctor": return true;
                case "get_MetadataToken": result = new MetadataToken(TokenType.Param, 0).ToInt32(); return true;
                case "GetOptionalCustomModifiers" or "GetRequiredCustomModifiers":
                    result = TypeArray(vm, site, []);
                    return true;
                case "GetModifiedParameterType": throw new NotSupportedException();
                case "get_DefaultValue" or "get_RawDefaultValue" or "get_HasDefaultValue": throw new NotImplementedException();
                default: return false;
            }
        }

        internal static bool TryGuestParameterField(ManagedVm vm, FieldReference field, object? target, bool write, ref object? value)
        {
            if (field.DeclaringType.FullName != ParameterInfoName || target is not GuestObject parameter ||
                FrameworkTypeDefinition(field.DeclaringType) is not { } type || !vm.IsStrictSubclass(parameter.Type, field.DeclaringType) ||
                type.Fields.FirstOrDefault(candidate => candidate.IsFamily && !candidate.IsStatic &&
                    candidate.Name == field.Name && Matches(candidate.FieldType, field.FieldType)) is not { } storage)
            {
                return false;
            }

            if (write) parameter.Fields[storage] = vm.ConvertValue(value, storage.FieldType, GenericContext.Empty);
            else value = ReadGuestParameterField(parameter, storage);
            return true;
        }

        private static object? ReadGuestParameterField(GuestObject target, FieldDefinition field) =>
            target.Fields.TryGetValue(field, out var value) ? value : field.Name is "AttrsImpl" or "PositionImpl" ? 0 : null;

        private static bool CustomModifiers(ManagedVm vm, MethodReference site, object? target, out object? result)
        {
            result = null;
            if (site.Name is not ("GetRequiredCustomModifiers" or "GetOptionalCustomModifiers" or "GetModifiedFieldType" or
                    "GetModifiedPropertyType" or "GetModifiedParameterType") || !site.HasThis || site.Parameters.Count != 0 || !ValidScalarSignature(site))
            {
                return false;
            }

            (TypeReference Raw, GenericContext Context, string Getter)? source = (target, site.DeclaringType.FullName) switch
            {
                (BclField f, "System.Reflection.FieldInfo") => (f.Metadata.FieldType, GenericContext.For(f.DeclaringType), "GetModifiedFieldType"),
                (BclProperty p, "System.Reflection.PropertyInfo") => (p.Metadata.PropertyType, GenericContext.For(p.DeclaringType), "GetModifiedPropertyType"),
                (BclParameter p, "System.Reflection.ParameterInfo") => (p.Parameter?.ParameterType ?? p.Method.Metadata.ReturnType,
                    GenericContext.For(p.Method.DeclaringType) with { Methods = p.Method.MethodArguments ?? [] }, "GetModifiedParameterType"),
                _ => null
            };
            if (source is not { } member) return false;
            if (site.Name == member.Getter && CapabilityType(site.ReturnType, "System.Type"))
            {
                result = ModifiedType(vm, member.Raw, member.Context);
                return true;
            }
            if (site.Name is not ("GetRequiredCustomModifiers" or "GetOptionalCustomModifiers") ||
                site.ReturnType is not ArrayType { IsVector: true } array || !CapabilityType(array.ElementType, "System.Type")) return false;
            result = TypeArray(vm, array.ElementType, SignatureModifiers(vm, member.Raw, member.Context,
                site.Name == "GetRequiredCustomModifiers"), shareEmpty: false);
            return true;
        }

        private static object? ParameterDefault(ManagedVm vm, ParameterDefinition parameter, GenericContext scope, bool raw = false)
        {
            if (parameter.HasConstant)
            {
                if (raw || parameter.Constant == null)
                {
                    return parameter.Constant;
                }

                var type = vm.ResolveType(parameter.ParameterType, scope);
                if (IsBoundEnumType(type))
                {
                    return new BoundEnumConstant(type, Convert.ToInt32(parameter.Constant));
                }

                return vm.ConvertValue(parameter.Constant, type, GenericContext.Empty);
            }
            foreach (var attribute in parameter.CustomAttributes)
            {
                if (!PackageAssemblies.IsFramework(PackageAssemblies.Scope(attribute.AttributeType)))
                {
                    continue;
                }

                if (attribute.AttributeType.FullName == "System.Runtime.CompilerServices.DecimalConstantAttribute"
                                    && attribute.ConstructorArguments is [var scale, var sign, var high, var middle, var low])
                {
                    static int Word(object value) => value is uint u ? unchecked((int)u) : (int)value;
                    return new decimal(Word(low.Value), Word(middle.Value), Word(high.Value), (byte)sign.Value != 0, (byte)scale.Value);
                }
                if (attribute.AttributeType.FullName == "System.Runtime.CompilerServices.DateTimeConstantAttribute"
                    && attribute.ConstructorArguments is [var ticks])
                {
                    return new DateTime((long)ticks.Value);
                }
            }
            return parameter.IsOptional ? Missing.Value : DBNull.Value;
        }
    }
}
