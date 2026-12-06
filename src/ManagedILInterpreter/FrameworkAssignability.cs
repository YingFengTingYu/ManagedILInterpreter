using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal partial class ManagedVm
    {
        private const string Collections = "System.Collections.Generic.";

        internal bool IsStrictSubclass(TypeReference type, TypeReference expected)
        {
            if (TypeKey(type) == TypeKey(expected))
            {
                return false;
            }
            // RuntimeType considers all other types, including interfaces, subclasses of Object.
            if (expected.MetadataType == MetadataType.Object)
            {
                return true;
            }

            for (int depth = 0; depth < 256; depth++)
            {
                TypeReference? parent;
                if ((FindGuestType(type) ?? ManagedBcl.FrameworkTypeDefinition(type)) is { } definition)
                {
                    parent = definition.BaseType == null ? null : ResolveType(definition.BaseType, GenericContext.For(type));
                }
                else if (type is GenericParameter parameter)
                {
                    parent = parameter.Constraints.Select(c => c.ConstraintType).FirstOrDefault(t =>
                                        FindGuestType(t) is { IsInterface: false } || FrameworkClassParent(t) || FrameworkParents(t).Any(FrameworkClassParent));
                }
                else
                {
                    parent = FrameworkParents(type).FirstOrDefault(FrameworkClassParent);
                }

                if (parent == null)
                {
                    return false;
                }

                if (TypeKey(parent) == TypeKey(expected))
                {
                    return true;
                }

                type = parent;
            }
            throw new VmFaultException("Mod base class chain is too large.");
        }

        // Maintain the distinction between class ancestry and implemented interfaces when
        // following a statically mapped platform relationship. Guest classes use Cecil metadata.
        private static bool FrameworkClassParent(TypeReference t) =>
            PackageAssemblies.IsFramework(PackageAssemblies.Scope(t)) &&
                (t is GenericInstanceType { ElementType.FullName: Collections + "Comparer`1" } || t.FullName is
                "System.Object" or "System.ValueType" or "System.Enum" or "System.Array" or "System.Delegate" or "System.MulticastDelegate"
                or "System.Linq.Expressions.LambdaExpression" or "System.Linq.Expressions.Expression"
                or ManagedBcl.CallSiteName or ManagedBcl.CallSiteBinderName or ManagedBcl.DynamicMetaObjectBinderName
                or ManagedBcl.ConvertBinderName or ManagedBcl.GetMemberBinderName or ManagedBcl.SetMemberBinderName
                or "System.Exception" or "System.SystemException" or "System.AggregateException" or "System.ArgumentException" or "System.ArithmeticException"
                or "System.IO.IOException" or "System.MissingMemberException" or "System.MemberAccessException" or "System.TypeLoadException"
                or "System.Reflection.MethodBase" or "System.Reflection.MemberInfo" or "System.Reflection.Binder");

        private static GenericParameterAttributes FrameworkVariance(GenericInstanceType type, int index)
        {
            var name = type.ElementType.FullName;
            if (name.StartsWith("System.Func`", StringComparison.Ordinal) || name == "System.Converter`2")
            {
                return index == type.GenericArguments.Count - 1 ? GenericParameterAttributes.Covariant : GenericParameterAttributes.Contravariant;
            }

            if (name.StartsWith("System.Action`", StringComparison.Ordinal) ||
                            name is "System.EventHandler`1" or "System.EventHandler`2" or "System.Predicate`1" or "System.Comparison`1"
                                or "System.IComparable`1" or Collections + "IComparer`1" or Collections + "IEqualityComparer`1")
            {
                return GenericParameterAttributes.Contravariant;
            }

            return name is Collections + "IEnumerable`1" or Collections + "IEnumerator`1" or Collections + "IReadOnlyList`1"
                            or Collections + "IReadOnlyCollection`1" or ManagedBcl.AsyncEnumerableName or ManagedBcl.AsyncEnumeratorName
                            or "System.Linq.IOrderedEnumerable`1" or "System.Linq.IGrouping`2"
                            ? GenericParameterAttributes.Covariant : GenericParameterAttributes.NonVariant;
        }

        private static TypeReference FrameworkType(TypeReference context, string name, params TypeReference[] args)
        {
            int dot = name.LastIndexOf('.');
            var module = context.Module;
            var reference = new TypeReference(name[..dot], name[(dot + 1)..], module, module.TypeSystem.CoreLibrary);
            if (args.Length == 0)
            {
                return reference;
            }

            var instance = new GenericInstanceType(reference);
            foreach (var arg in args)
            {
                instance.GenericArguments.Add(arg);
            }

            return instance;
        }

        // Relationships of the framework types represented by the interpreter. Guest types
        // get their base/interface lists and variance directly from their package's metadata.
        private static IEnumerable<TypeReference> FrameworkParents(TypeReference type)
        {
            if (type is ArrayType array)
            {
                yield return FrameworkType(type, "System.Array");
                if (array.IsVector && array.ElementType is not (PointerType or FunctionPointerType))
                {
                    yield return FrameworkType(type, Collections + "IList`1", array.ElementType);
                    yield return FrameworkType(type, Collections + "IReadOnlyList`1", array.ElementType);
                }
                yield break;
            }
            if (!PackageAssemblies.IsFramework(PackageAssemblies.Scope(type)))
            {
                yield break;
            }

            var name = type.GetElementType().FullName;
            TypeReference Parent(string fullName, params TypeReference[] args) => FrameworkType(type, fullName, args);
            if (ManagedBcl.ArrayPoolFrameworkBase(type) is { } poolBase)
            {
                yield return poolBase;
            }
            if (ManagedBcl.IsTaskAwaiterType(name))
            {
                yield return Parent(ManagedBcl.CriticalNotifyCompletionName);
            }

            if (ManagedBcl.IsBoundEnumType(type))
            {
                yield return Parent("System.Enum");
            }
            if (ManagedBcl.IsValueTuple(type))
            {
                yield return Parent("System.IComparable");
                yield return Parent("System.IComparable`1", type);
                yield return Parent("System.IEquatable`1", type);
                yield return Parent("System.Collections.IStructuralComparable");
                yield return Parent("System.Collections.IStructuralEquatable");
                yield return Parent("System.Runtime.CompilerServices.ITuple");
            }
            if (type is GenericInstanceType g && g.GenericArguments.Count != 0)
            {
                if (ManagedBcl.IsReferenceTuple(type))
                {
                    yield return Parent("System.IComparable");
                    yield return Parent("System.Collections.IStructuralComparable");
                    yield return Parent("System.Collections.IStructuralEquatable");
                    yield return Parent("System.Runtime.CompilerServices.ITuple");
                }
                var element = g.GenericArguments[0];
                switch (name)
                {
                    case ManagedBcl.TypedCallSiteName:
                        yield return Parent(ManagedBcl.CallSiteName);
                        break;
                    case "System.Threading.Tasks.Task`1" when g.GenericArguments.Count == 1:
                        yield return Parent("System.Threading.Tasks.Task");
                        break;
                    case Collections + "List`1" or "System.Collections.ObjectModel.ReadOnlyCollection`1":
                        yield return Parent(Collections + "IList`1", element);
                        yield return Parent(Collections + "IReadOnlyList`1", element);
                        yield return Parent("System.Collections.IList");
                        break;
                    case Collections + "HashSet`1":
                        yield return Parent(Collections + "ISet`1", element);
                        yield return Parent(Collections + "IReadOnlySet`1", element);
                        break;
                    case "System.Collections.Concurrent.ConcurrentQueue`1":
                        yield return Parent("System.Collections.Concurrent.IProducerConsumerCollection`1", element);
                        yield return Parent(Collections + "IReadOnlyCollection`1", element);
                        break;
                    case Collections + "Queue`1" or Collections + "Stack`1":
                        yield return Parent(Collections + "IReadOnlyCollection`1", element);
                        yield return Parent("System.Collections.ICollection");
                        break;
                    case Collections + "LinkedList`1":
                        yield return Parent(Collections + "ICollection`1", element);
                        yield return Parent(Collections + "IReadOnlyCollection`1", element);
                        yield return Parent("System.Collections.ICollection");
                        yield return Parent("System.Runtime.Serialization.ISerializable");
                        yield return Parent("System.Runtime.Serialization.IDeserializationCallback");
                        break;
                    case Collections + "LinkedList`1/Enumerator":
                        yield return Parent(Collections + "IEnumerator`1", element);
                        yield return Parent("System.Runtime.Serialization.ISerializable");
                        yield return Parent("System.Runtime.Serialization.IDeserializationCallback");
                        break;
                    case "System.SZGenericArrayEnumerator`1":
                        yield return Parent(Collections + "IEnumerator`1", element);
                        yield return Parent("System.SZGenericArrayEnumeratorBase");
                        break;
                    case Collections + "PriorityQueue`2/UnorderedItemsCollection" when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IReadOnlyCollection`1", Parent("System.ValueTuple`2", element, g.GenericArguments[1]));
                        yield return Parent("System.Collections.ICollection");
                        break;
                    case Collections + "PriorityQueue`2/UnorderedItemsCollection/Enumerator" when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IEnumerator`1", Parent("System.ValueTuple`2", element, g.GenericArguments[1]));
                        break;
                    case "System.Collections.Concurrent.IProducerConsumerCollection`1":
                        yield return Parent(Collections + "IEnumerable`1", element);
                        yield return Parent("System.Collections.ICollection");
                        break;
                    case Collections + "Dictionary`2" or ManagedBcl.ReadOnlyDictionaryName or ManagedBcl.ConcurrentDictionaryName
                        when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IDictionary`2", element, g.GenericArguments[1]);
                        yield return Parent(Collections + "IReadOnlyDictionary`2", element, g.GenericArguments[1]);
                        yield return Parent("System.Collections.IDictionary");
                        break;
                    case Collections + "Dictionary`2/KeyCollection" or Collections + "Dictionary`2/ValueCollection" when g.GenericArguments.Count == 2:
                        var projected = name.EndsWith("/KeyCollection", StringComparison.Ordinal) ? element : g.GenericArguments[1];
                        yield return Parent(Collections + "ICollection`1", projected);
                        yield return Parent(Collections + "IReadOnlyCollection`1", projected);
                        yield return Parent("System.Collections.ICollection");
                        break;
                    case Collections + "Dictionary`2/KeyCollection/Enumerator" or Collections + "Dictionary`2/ValueCollection/Enumerator" when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IEnumerator`1", name.EndsWith("/KeyCollection/Enumerator", StringComparison.Ordinal) ? element : g.GenericArguments[1]);
                        break;
                    case Collections + "IDictionary`2" or Collections + "IReadOnlyDictionary`2" when g.GenericArguments.Count == 2:
                        var pair = Parent(Collections + "KeyValuePair`2", element, g.GenericArguments[1]);
                        yield return Parent(name == Collections + "IDictionary`2" ? Collections + "ICollection`1" : Collections + "IReadOnlyCollection`1", pair);
                        break;
                    case Collections + "IList`1" or Collections + "ISet`1":
                        yield return Parent(Collections + "ICollection`1", element);
                        break;
                    case Collections + "IReadOnlyList`1" or Collections + "IReadOnlySet`1":
                        yield return Parent(Collections + "IReadOnlyCollection`1", element);
                        break;
                    case Collections + "ICollection`1" or Collections + "IReadOnlyCollection`1" or "System.Linq.IOrderedEnumerable`1":
                        yield return Parent(Collections + "IEnumerable`1", element);
                        break;
                    case "System.Linq.IGrouping`2" when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IEnumerable`1", g.GenericArguments[1]);
                        break;
                    case Collections + "IEnumerable`1":
                        yield return Parent("System.Collections.IEnumerable");
                        break;
                    case Collections + "List`1/Enumerator" or Collections + "HashSet`1/Enumerator" or Collections + "Queue`1/Enumerator" or Collections + "Stack`1/Enumerator":
                        yield return Parent(Collections + "IEnumerator`1", element);
                        break;
                    case Collections + "Dictionary`2/Enumerator" when g.GenericArguments.Count == 2:
                        yield return Parent(Collections + "IEnumerator`1", Parent(Collections + "KeyValuePair`2", element, g.GenericArguments[1]));
                        yield return Parent("System.Collections.IDictionaryEnumerator");
                        break;
                    case Collections + "IEnumerator`1":
                        yield return Parent("System.Collections.IEnumerator");
                        yield return Parent("System.IDisposable");
                        break;
                    case ManagedBcl.AsyncEnumeratorName:
                        yield return Parent(ManagedBcl.AsyncDisposableName);
                        break;
                    case Collections + "Comparer`1":
                        yield return Parent(Collections + "IComparer`1", element);
                        yield return Parent("System.Collections.IComparer");
                        break;
                    case Collections + "ComparisonComparer`1": yield return Parent(Collections + "Comparer`1", element); break;
                    case Collections + "EqualityComparer`1": yield return Parent(Collections + "IEqualityComparer`1", element); break;
                }
                if (name.StartsWith("System.Func`", StringComparison.Ordinal) || name.StartsWith("System.Action`", StringComparison.Ordinal) ||
                    name is "System.Predicate`1" or "System.Comparison`1" or "System.Converter`2" or "System.EventHandler`1" or "System.EventHandler`2" or ManagedBcl.WeakTableCallbackName)
                {
                    yield return Parent("System.MulticastDelegate");
                }
            }
            switch (name)
            {
                case ManagedBcl.DynamicMetaObjectBinderName: yield return Parent(ManagedBcl.CallSiteBinderName); break;
                case ManagedBcl.ConvertBinderName or ManagedBcl.GetMemberBinderName or ManagedBcl.SetMemberBinderName:
                    yield return Parent(ManagedBcl.DynamicMetaObjectBinderName); break;
                case "System.RuntimeType": yield return Parent("System.Reflection.TypeInfo"); break;
                case "System.DefaultBinder": yield return Parent("System.Reflection.Binder"); break;
                case "System.Reflection.RuntimeMethodBody": yield return Parent("System.Reflection.MethodBody"); break;
                case "System.Reflection.RuntimeLocalVariableInfo": yield return Parent("System.Reflection.LocalVariableInfo"); break;
                case "System.Reflection.RuntimeExceptionHandlingClause": yield return Parent("System.Reflection.ExceptionHandlingClause"); break;
                case "System.Reflection.TypeInfo":
                    yield return Parent("System.Type");
                    yield return Parent("System.Reflection.IReflectableType");
                    break;
                case ManagedBcl.CriticalNotifyCompletionName:
                    yield return Parent(ManagedBcl.NotifyCompletionName);
                    break;
                case Collections + "ReferenceEqualityComparer":
                    yield return Parent(Collections + "IEqualityComparer`1", type.Module.TypeSystem.Object);
                    yield return Parent("System.Collections.IEqualityComparer");
                    break;
                case "System.StringComparer":
                    yield return Parent(Collections + "IComparer`1", type.Module.TypeSystem.String);
                    yield return Parent(Collections + "IEqualityComparer`1", type.Module.TypeSystem.String);
                    yield return Parent("System.Collections.IComparer");
                    yield return Parent("System.Collections.IEqualityComparer");
                    break;
                case "System.IO.DirectoryInfo": yield return Parent("System.IO.FileSystemInfo"); break;
                case "System.Runtime.Serialization.FormatterConverter": yield return Parent("System.Runtime.Serialization.IFormatterConverter"); break;
                case "System.Linq.Expressions.Expression`1": yield return Parent("System.Linq.Expressions.LambdaExpression"); break;
                case "System.Linq.Expressions.ParameterExpression" or "System.Linq.Expressions.LambdaExpression"
                    or "System.Linq.Expressions.ConstantExpression" or "System.Linq.Expressions.MemberExpression"
                    or "System.Linq.Expressions.BinaryExpression" or "System.Linq.Expressions.MethodCallExpression":
                    yield return Parent("System.Linq.Expressions.Expression"); break;
                case "System.SystemException" or "System.ApplicationException" or "System.AggregateException": yield return Parent("System.Exception"); break;
                case "System.IO.EndOfStreamException" or "System.IO.FileLoadException" or "System.IO.FileNotFoundException": yield return Parent("System.IO.IOException"); break;
                case "System.ArgumentNullException" or "System.ArgumentOutOfRangeException": yield return Parent("System.ArgumentException"); break;
                case "System.DivideByZeroException" or "System.OverflowException": yield return Parent("System.ArithmeticException"); break;
                case "System.MissingMethodException" or "System.MissingFieldException": yield return Parent("System.MissingMemberException"); break;
                case "System.MissingMemberException": yield return Parent("System.MemberAccessException"); break;
                case "System.EntryPointNotFoundException": yield return Parent("System.TypeLoadException"); break;
                case "System.Globalization.CultureNotFoundException": yield return Parent("System.ArgumentException"); break;
                case "System.ArgumentException" or "System.InvalidCastException" or "System.ArrayTypeMismatchException"
                    or "System.AccessViolationException" or "System.Runtime.InteropServices.InvalidOleVariantTypeException"
                    or "System.FormatException" or "System.NullReferenceException" or "System.InvalidOperationException"
                    or "System.RankException" or "System.ArithmeticException" or "System.IndexOutOfRangeException"
                    or "System.MemberAccessException" or "System.TypeLoadException" or "System.NotSupportedException"
                    or "System.NotImplementedException" or "System.Reflection.AmbiguousMatchException" or "System.Reflection.ReflectionTypeLoadException"
                    or "System.IO.IOException" or "System.UnauthorizedAccessException" or "System.Reflection.TargetParameterCountException" or Collections + "KeyNotFoundException":
                    yield return Parent("System.SystemException"); break;
                case "System.Reflection.TargetInvocationException" or "System.Reflection.InvalidFilterCriteriaException":
                    yield return Parent("System.ApplicationException"); break;
                case "System.Diagnostics.UnreachableException": yield return Parent("System.Exception"); break;
                case "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo":
                    yield return Parent("System.Reflection.MethodBase"); break;
                case "System.Type" or "System.Reflection.MethodBase" or "System.Reflection.FieldInfo" or
                    "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo":
                    yield return Parent("System.Reflection.MemberInfo"); break;
                case "System.MulticastDelegate": yield return Parent("System.Delegate"); break;
                case "System.AssemblyLoadEventHandler" or "System.ResolveEventHandler" or ManagedBcl.TypeFilterName:
                    yield return Parent("System.MulticastDelegate"); break;
                case "System.Delegate": yield return Parent("System.ICloneable"); break;
                case "System.Array":
                    yield return Parent("System.Collections.IList");
                    yield return Parent("System.ICloneable");
                    yield return Parent("System.Collections.IStructuralComparable");
                    yield return Parent("System.Collections.IStructuralEquatable");
                    break;
                case "System.Collections.IList" or "System.Collections.IDictionary": yield return Parent("System.Collections.ICollection"); break;
                case ManagedBcl.ExceptionDataDictionaryName: yield return Parent("System.Collections.IDictionary"); break;
                case "System.Collections.ICollection": yield return Parent("System.Collections.IEnumerable"); break;
                case "System.Enum":
                    yield return Parent("System.ValueType");
                    yield return Parent("System.IComparable");
                    yield return Parent("System.IConvertible");
                    yield return Parent("System.ISpanFormattable");
                    break;
                case "System.ISpanFormattable": yield return Parent("System.IFormattable"); break;
                case "System.String":
                    yield return Parent("System.ICloneable");
                    yield return Parent(Collections + "IEnumerable`1", type.Module.TypeSystem.Char);
                    break;
                case "System.Threading.CancellationTokenSource":
                    yield return Parent("System.IDisposable");
                    break;
            }
            if (type.IsValueType)
            {
                yield return Parent("System.ValueType");
            }

            if (ManagedBcl.IsWideNumericType(type) && ScalarInterfaces(type) is { } wideInterfaces)
            {
                foreach (var contract in wideInterfaces)
                {
                    yield return contract;
                }
                yield break;
            }

            if (type.IsPrimitive || name is "System.String" or "System.Decimal" or "System.Guid" or "System.TimeSpan" or "System.DateTime" or "System.DateTimeOffset")
            {
                yield return Parent("System.IComparable");
                yield return Parent("System.IComparable`1", type);
                yield return Parent("System.IEquatable`1", type);
                if (name is not ("System.Guid" or "System.DateTimeOffset" or "System.TimeSpan" or "System.IntPtr" or "System.UIntPtr"))
                {
                    yield return Parent("System.IConvertible");
                }
            }
        }
    }

    internal static partial class ManagedBcl
    {
        internal static bool IsNumericInterface(TypeReference type) =>
            type is GenericInstanceType contract && contract.GenericArguments.Count > 0 && ScalarPlatformType(contract) &&
            (contract.Namespace == "System.Numerics" ||
             contract.ElementType.FullName is "System.IParsable`1" or "System.ISpanParsable`1" or "System.IUtf8SpanParsable`1") &&
            FrameworkInterfaceDefinition(contract) != null;

        internal static bool IsVariantInstance(ManagedVm vm, object value, TypeReference expected)
        {
            if (value is GuestChannelEnumeration enumeration && vm.IsGuestAssignable(enumeration.EnumeratorType, expected))
            {
                return true;
            }
            if (value is IFrameworkValue model)
            {
                return vm.IsGuestAssignable(model.Type, expected);
            }
            if (EmitBuilderType(value) is { } builderType)
            {
                return vm.IsGuestAssignable(builderType, expected);
            }
            if ((IsNumericInterface(expected) || value is System.Numerics.BigInteger || value is (Half or Int128 or UInt128) &&
                ManagedVm.KnownInterfaceName(OpenName(expected))) && RuntimeTypeOf(vm, expected.Module, value) is { } scalar)
            {
                return vm.IsGuestAssignable(scalar, expected);
            }

            return value is string && vm.IsGuestAssignable(expected.Module.TypeSystem.String, expected);
        }
    }
}
