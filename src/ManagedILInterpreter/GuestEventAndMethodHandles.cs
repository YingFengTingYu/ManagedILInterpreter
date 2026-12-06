using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private sealed record GuestEvent(EventDefinition Definition, TypeReference Declaring, TypeReference Reflected)
        {
            public MethodDefinition? Add => VisibleAccessor(Definition.AddMethod);
            public MethodDefinition? Remove => VisibleAccessor(Definition.RemoveMethod);
            public MethodDefinition? Raise => VisibleAccessor(Definition.InvokeMethod);

            public MethodDefinition? VisibleAccessor(MethodDefinition? method) =>
                method?.IsPrivate == true && !Matches(Declaring, Reflected) ? null : method;
        }
        private readonly record struct GuestMethodHandle(BclMethod? Method, MappedMethod? ArrayMethod = null)
        {
            public override int GetHashCode() => Method?.GetHashCode() ?? ArrayMethod?.GetHashCode() ?? 0;
        }

        private readonly record struct GuestFieldHandle(BclField? Field)
        {
            public bool Equals(GuestFieldHandle other) => Field == null || other.Field == null ? Field == other.Field :
                Field.Metadata == other.Field.Metadata && FieldOwnerKey(Field.Metadata, Field.DeclaringType) ==
                FieldOwnerKey(other.Field.Metadata, other.Field.DeclaringType);

            public override int GetHashCode() => Field == null ? 0 :
                HashCode.Combine(Field.Metadata, FieldOwnerKey(Field.Metadata, Field.DeclaringType));
        }

        // Instance fields in reference-type instantiations share their runtime descriptor.
        // Static fields keep the identity of the exact owner because their storage is separate.
        private static string FieldOwnerKey(FieldDefinition field, TypeReference owner) =>
            field.IsStatic || owner is not GenericInstanceType instance ? ReflectionKey(owner) :
                CanonicalFieldOwner(instance);

        private static string CanonicalFieldOwner(GenericInstanceType type) =>
            ReflectionKey(type.ElementType) + "<" + string.Join(",", type.GenericArguments.Select(argument => argument switch
            {
                GenericInstanceType { IsValueType: true } value => CanonicalFieldOwner(value),
                GenericParameter or PointerType or ByReferenceType or FunctionPointerType or { IsValueType: true } => ReflectionKey(argument),
                _ => "#reference"
            })) + ">";

        private static bool TryEventOrHandle(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = site.DeclaringType.FullName;
            if (owner == "System.RuntimeFieldHandle")
            {
                return TryHandleComparison<GuestFieldHandle>(site, target, args, out result);
            }
            if (owner == "System.RuntimeMethodHandle" && TryHandleComparison<GuestMethodHandle>(site, target, args, out result))
            {
                return true;
            }
            if (owner == "System.RuntimeMethodHandle" && ScalarPlatformType(site.DeclaringType) &&
                site.Name == "GetFunctionPointer" && site.HasThis && !site.HasGenericParameters &&
                args.Length == 0 && site.ReturnType.MetadataType == MetadataType.IntPtr && target is GuestMethodHandle { Method: { } pointerMethod })
            {
                if (IsOpen(vm, pointerMethod.DeclaringType) || pointerMethod.Metadata.HasGenericParameters &&
                    (pointerMethod.MethodArguments == null || pointerMethod.MethodArguments.Any(t => IsOpen(vm, t))) ||
                    IsFrameworkMetadata(pointerMethod.Metadata.DeclaringType) || !pointerMethod.Metadata.HasBody || pointerMethod.Metadata.IsAbstract)
                {
                    throw new InvalidOperationException("A guest function handle requires a closed managed method body.");
                }

                var reference = ReflectedSite(pointerMethod.Metadata, pointerMethod.DeclaringType, pointerMethod.MethodArguments);
                result = vm.FunctionPointer(reference, GenericContext.Empty, null, pointerMethod.Metadata);
                return true;
            }
            if (site.Name == "get_MethodHandle" &&
                owner is "System.Reflection.MethodInfo" or "System.Reflection.MethodBase" or "System.Reflection.ConstructorInfo")
            {
                result = target switch
                {
                    BclMethod method => new GuestMethodHandle(method with { ReflectedType = method.DeclaringType }),
                    MappedMethod { Site.DeclaringType: ArrayType } array => new GuestMethodHandle(null, array),
                    _ => null
                };
                return result != null;
            }
            if (owner == "System.Reflection.MethodBase" && site.Name == "GetMethodFromHandle" && args.Length is 1 or 2)
            {
                var declaring = args.Length == 2 && args[1] is VmTypeHandle typeHandle ? typeHandle.Type : null;
                if (args[0] is GuestMethodHandle { ArrayMethod: { } arrayMethod })
                {
                    if (args.Length == 2 && (declaring == null || !Matches(arrayMethod.Site.DeclaringType, declaring)))
                    {
                        throw new ArgumentException("Invalid declaring type for the supplied method handle.");
                    }
                    result = arrayMethod;
                    return true;
                }
                BclMethod? bound = args[0] switch
                {
                    GuestMethodHandle handle => handle.Method,
                    MethodReference token when vm.MetadataMethod(token, GenericContext.For(declaring ?? token.DeclaringType)) is { } m
                        => new BclMethod(m.Method, m.Type, m.Type, token is GenericInstanceMethod g ? g.GenericArguments.ToArray() : null),
                    _ => null
                };
                if (bound == null || args.Length == 1 && bound.Metadata.DeclaringType.HasGenericParameters)
                {
                    throw new ArgumentException("Invalid declaring type for the supplied method handle.");
                }

                if (declaring == null)
                {
                    result = bound;
                    return true;
                }

                var actual = vm.HandleDeclaringType(declaring, bound.Metadata.DeclaringType) ??
                    throw new ArgumentException("Invalid declaring type for the supplied method handle.");
                result = bound with { DeclaringType = actual, ReflectedType = declaring };
                return true;
            }
            if (owner == "System.Reflection.FieldInfo" && site.Name == "get_FieldHandle" && target is BclField field)
            {
                result = field.Metadata.IsLiteral ? throw new NotSupportedException("A literal field has no runtime handle.") :
                    new GuestFieldHandle(field with { ReflectedType = field.DeclaringType });
                return true;
            }
            if (owner == "System.Reflection.FieldInfo" && site.Name == "GetFieldFromHandle" && args.Length is 1 or 2)
            {
                var bound = args[0] switch
                {
                    GuestFieldHandle handle => handle.Field,
                    FieldReference token when vm.MetadataField(token, GenericContext.Empty) is { } match =>
                        new BclField(match.Field, match.Owner, match.Owner),
                    _ => null
                } ?? throw new ArgumentException("Invalid guest field handle.", "handle");

                if (args.Length == 1 && bound.Metadata.DeclaringType.HasGenericParameters)
                {
                    throw new ArgumentException("A generic field handle requires its declaring type.");
                }
                var declaring = args.Length == 2 && args[1] is VmTypeHandle { Type: { } supplied } ? supplied : bound.DeclaringType;
                if (TypeDeclaration(vm, declaring) != bound.Metadata.DeclaringType ||
                    FieldOwnerKey(bound.Metadata, declaring) != FieldOwnerKey(bound.Metadata, bound.DeclaringType))
                {
                    throw new ArgumentException("Invalid declaring type for the supplied field handle.");
                }

                result = bound with { DeclaringType = declaring, ReflectedType = declaring };
                return true;
            }
            if (target is not GuestEvent e || owner is not ("System.Reflection.EventInfo" or "System.Reflection.MemberInfo"))
            {
                return false;
            }

            var metadata = e.Definition;
            bool includeNonPublic = site.Name.StartsWith("get_", StringComparison.Ordinal) || args is [true];
            BclMethod? Accessor(MethodDefinition? m) => m == null || (!m.IsPublic && !includeNonPublic)
                ? null : new BclMethod(m, e.Declaring, e.Reflected);
            switch (site.Name)
            {
                case "get_Name": result = metadata.Name; return true;
                case "get_DeclaringType": result = new BclType(e.Declaring); return true;
                case "get_ReflectedType": result = new BclType(e.Reflected); return true;
                case "get_MemberType": result = (int)System.Reflection.MemberTypes.Event; return true;
                case "get_MetadataToken": result = FrameworkMetadataToken(metadata); return true;
                case "get_Attributes": result = (int)metadata.Attributes; return true;
                case "get_IsSpecialName": result = metadata.IsSpecialName; return true;
                case "get_EventHandlerType": result = new BclType(vm.ResolveType(metadata.EventType, GenericContext.For(e.Declaring))); return true;
                case "get_IsMulticast":
                    var handlerType = vm.ResolveType(metadata.EventType, GenericContext.For(e.Declaring));
                    var multicast = new TypeReference("System", "MulticastDelegate", site.Module, site.Module.TypeSystem.CoreLibrary);
                    result = vm.IsStrictSubclass(handlerType, multicast); return true;
                case "get_AddMethod" or "GetAddMethod": result = Accessor(e.Add); return true;
                case "get_RemoveMethod" or "GetRemoveMethod": result = Accessor(e.Remove); return true;
                case "get_RaiseMethod" or "GetRaiseMethod": result = Accessor(e.Raise); return true;
                case "GetOtherMethods":
                    var others = metadata.OtherMethods.Select(m => Accessor(e.VisibleAccessor(m))).OfType<BclMethod>().ToArray();
                    var methods = vm.NewArray(((ArrayType)site.ReturnType).ElementType, GenericContext.Empty, others.Length);
                    for (int i = 0; i < others.Length; i++)
                    {
                        methods.SetValue(others[i], i);
                    }

                    result = methods; return true;
                case "AddEventHandler" or "RemoveEventHandler" when args is [var receiver, var handler]:
                    var accessor = site.Name == "AddEventHandler" ? e.Add : e.Remove;
                    if (accessor?.IsPublic != true)
                    {
                        throw new InvalidOperationException("No public event accessor.");
                    }

                    InvokeMember(vm, accessor, e.Declaring, receiver, [handler]); return true;
                default: return false;
            }
        }
    }

    internal partial class ManagedVm
    {
        internal TypeReference? HandleDeclaringType(TypeReference reflected, TypeDefinition declaration) =>
            Ancestors(reflected, frameworkMetadata: ManagedBcl.IsFrameworkMetadata(declaration))
                .FirstOrDefault(candidate => candidate.Definition == declaration).Type;
    }
}
