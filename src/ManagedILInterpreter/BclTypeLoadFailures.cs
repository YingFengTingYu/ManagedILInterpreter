using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        internal readonly ConditionalWeakTable<ReflectionTypeLoadException, ManagedBcl.TypeLoadFailure> TypeLoadFailures = new();
        internal readonly ConditionalWeakTable<TypeLoadException, string> MissingTypeNames = new();
    }

    internal static partial class ManagedBcl
    {
        internal sealed record TypeLoadFailure(Array Types, Array LoaderExceptions);

        private static Array PopulateEnumeratedTypes(ManagedVm vm, ModuleDefinition caller, IEnumerable<TypeDefinition> types,
            Array result, bool exported, bool emitBuilder)
        {
            List<Exception>? failures = null;
            var dependencies = new TypeEnumerationDependencies(vm);
            int index = 0;
            foreach (var type in types)
            {
                try
                {
                    if (emitBuilder && OpenEmitBuilder(type) is { } builder)
                    {
                        result.SetValue(builder, index);
                    }
                    else
                    {
                        EnsureEmitTypeLoadable(vm, type);
                        dependencies.Check(type);
                        result.SetValue(InternType(vm, new BclType(type)), index);
                    }
                    index++;
                }
                catch (Exception ex) when (!exported && ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
                {
                    (failures ??= []).Add(ex);
                }
            }

            if (failures != null)
            {
                // Successful TypeDefs fill the front of the RuntimeType[] in metadata order.
                // The unfilled slots and loader exceptions each account for the failed TypeDefs.
                throw CreateTypeLoadFailure(vm, caller, result, failures);
            }
            return result;
        }

        private static void EnsureEmitTypeLoadable(ManagedVm vm, TypeDefinition type)
        {
            if (OpenEmitBuilder(type) == null) return;
            var error = new TypeLoadException($"Could not load type '{type.FullName}' from assembly '{type.Module.Assembly.Name.FullName}'.");
            vm.MissingTypeNames.Add(error, type.FullName);
            throw error;
        }

        private sealed class TypeEnumerationDependencies(ManagedVm vm)
        {
            private readonly HashSet<TypeDefinition> loaded = [];
            private readonly HashSet<TypeDefinition> visiting = [];

            internal void Check(TypeReference reference, int depth = 0)
            {
                vm.Tick();
                if (depth >= 256)
                {
                    throw new VmLimitException("Type dependencies exceed the mod nesting limit.");
                }

                if (reference is GenericInstanceType constructed)
                {
                    foreach (var argument in constructed.GenericArguments)
                    {
                        Check(argument, depth + 1);
                    }
                }
                else if (reference is ArrayType array)
                {
                    Check(array.ElementType, depth + 1);
                    return;
                }

                if (vm.Assemblies.Find(reference) is not { } definition || loaded.Contains(definition) || !visiting.Add(definition))
                {
                    return;
                }

                try
                {
                    if (definition.BaseType is { } parent)
                    {
                        Check(parent, depth + 1);
                    }
                    foreach (var entry in definition.Interfaces)
                    {
                        Check(entry.InterfaceType, depth + 1);
                    }
                    foreach (var parameter in definition.GenericParameters)
                    {
                        foreach (var constraint in parameter.Constraints)
                        {
                            Check(constraint.ConstraintType, depth + 1);
                        }
                    }
                    // CoreCLR needs the storage of value-type fields, including static fields.
                    // Reference fields and ordinary method signatures can be resolved later.
                    foreach (var field in definition.Fields)
                    {
                        vm.Tick();
                        var fieldType = field.FieldType;
                        while (fieldType is RequiredModifierType or OptionalModifierType)
                        {
                            vm.Tick();
                            fieldType = ((TypeSpecification)fieldType).ElementType;
                        }
                        if (fieldType.IsValueType)
                        {
                            Check(fieldType, depth + 1);
                        }
                    }
                    if (definition.IsExplicitLayout)
                    {
                        vm.CheckMaterializedLayout(reference);
                    }
                    loaded.Add(definition);
                }
                finally
                {
                    visiting.Remove(definition);
                }
            }
        }

        private static ReflectionTypeLoadException CreateTypeLoadFailure(ManagedVm vm, ModuleDefinition caller, Array types,
            IReadOnlyList<Exception?> failures)
        {
            var exceptionType = new TypeReference("System", "Exception", caller, caller.TypeSystem.CoreLibrary);
            var errors = vm.NewArray(exceptionType, GenericContext.Empty, failures.Count);
            for (int i = 0; i < failures.Count; i++)
            {
                vm.Tick();
                errors.SetValue(failures[i], i);
            }

            // The host exception can carry the loader errors for host diagnostics. The guest
            // views use VM arrays because interpreted types and exceptions can be guest values.
            var failure = new ReflectionTypeLoadException(null, failures.ToArray());
            vm.TypeLoadFailures.Add(failure, new TypeLoadFailure(types, errors));
            return failure;
        }

        private static bool TryTypeLoadFailure(ManagedVm vm, MethodReference site, object? target, out object? result)
        {
            result = null;
            if (target is not ReflectionTypeLoadException failure || !site.HasThis || site.Parameters.Count != 0 ||
                !ValidScalarSignature(site) || !vm.TypeLoadFailures.TryGetValue(failure, out var data))
            {
                return false;
            }

            bool ownMember = CapabilityType(site.DeclaringType, "System.Reflection.ReflectionTypeLoadException", "System.Reflection");
            if (ownMember && site.ReturnType is ArrayType { IsVector: true } array)
            {
                if (site.Name == "get_Types" && CapabilityType(array.ElementType, "System.Type"))
                {
                    result = data.Types;
                    return true;
                }
                if (site.Name == "get_LoaderExceptions" && CapabilityType(array.ElementType, "System.Exception"))
                {
                    result = data.LoaderExceptions;
                    return true;
                }
            }
            if (site.Name != "get_Message" || site.ReturnType.MetadataType != MetadataType.String ||
                !(ownMember || CapabilityType(site.DeclaringType, "System.Exception")))
            {
                return false;
            }

            var message = new StringBuilder(new ReflectionTypeLoadException(null, null).Message);
            foreach (var error in data.LoaderExceptions)
            {
                vm.Tick();
                if (error == null)
                {
                    continue;
                }
                string detail = ErrorMessage(vm, site.Module, error);
                if (message.Length + (long)Environment.NewLine.Length + detail.Length > MaxCollectionLength)
                {
                    throw new VmLimitException("Type load exception message exceeds the mod size limit.");
                }
                vm.ChargeBlock(detail.Length);
                message.AppendLine().Append(detail);
            }
            result = message.ToString();
            return true;
        }
    }
}
