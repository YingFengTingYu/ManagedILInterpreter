using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private const string CallSiteNamespace = "System.Runtime.CompilerServices";
        internal const string CallSiteName = CallSiteNamespace + ".CallSite";
        internal const string TypedCallSiteName = CallSiteName + "`1";
        internal const string CallSiteBinderName = CallSiteNamespace + ".CallSiteBinder";
        internal const string DynamicMetaObjectBinderName = "System.Dynamic.DynamicMetaObjectBinder";
        private static readonly ConditionalWeakTable<GuestObject, Dictionary<string, List<BclDelegate>>> CallSiteBinderRules = new();

        private sealed class GuestCallSite(GenericInstanceType type, GuestObject? binder, BclDelegate update) : IFrameworkValue
        {
            public GenericInstanceType SiteType { get; } = type;
            public TypeReference Type => SiteType;
            public TypeReference DelegateType => SiteType.GenericArguments[0];
            public GuestObject? Binder { get; } = binder;
            public BclDelegate Update { get; } = update;
            public BclDelegate? Target { get; set; } = binder == null ? null : update;
            public List<BclDelegate>? Rules { get; set; }
            public bool Matched { get; set; } = binder == null;
        }

        private static bool IsCallSiteType(TypeReference type, string name) =>
            CapabilityType(type, name, "System.Linq.Expressions");

        private static bool IsTypedCallSite(TypeReference type, TypeReference delegateType) =>
            type is GenericInstanceType { GenericArguments.Count: 1 } site &&
            IsCallSiteType(site.ElementType, TypedCallSiteName) && Matches(site.GenericArguments[0], delegateType);

        private static bool IsCallSiteArgument(ParameterDefinition parameter) =>
            IsCallSiteType(parameter.ParameterType, CallSiteBinderName);

        private static bool TryCallSite(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            if (site.ExplicitThis)
            {
                return false;
            }

            var owner = site.DeclaringType;
            bool binderBase = IsCallSiteType(owner, CallSiteBinderName);
            if (binderBase || IsCallSiteType(owner, DynamicMetaObjectBinderName))
            {
                if (!site.HasThis || target is not GuestObject binder || !vm.IsGuestAssignable(binder.Type, owner))
                {
                    return false;
                }

                if (site.Name == ".ctor" && site.CallingConvention == MethodCallingConvention.Default &&
                    site.Parameters.Count == 0 && site.ReturnType.MetadataType == MetadataType.Void)
                {
                    return true;
                }

                if (binderBase && site.Name == "CacheTarget" && site is GenericInstanceMethod { GenericArguments: [var cachedType] } &&
                    site.ReturnType.MetadataType == MetadataType.Void && site.Parameters is [{ ParameterType: var ruleType }] &&
                    Matches(ruleType, cachedType) && args[0] is BclDelegate rule && vm.IsGuestAssignable(rule.Type, cachedType))
                {
                    AddSiteRule(BinderRuleList(binder, cachedType), rule, 128);
                    return true;
                }

                // A guest override is selected by the ordinary virtual method dispatcher first.
                return binderBase && site.Name == "BindDelegate" && site is GenericInstanceMethod { GenericArguments: [var type] } &&
                    site.Parameters is [var callSite, { ParameterType: ArrayType { IsVector: true, ElementType.MetadataType: MetadataType.Object } }] &&
                    IsTypedCallSite(callSite.ParameterType, type) && Matches(site.ReturnType, type);
            }

            if (site.Name == "Create" && !site.HasThis && site.CallingConvention == MethodCallingConvention.Default && !site.HasGenericParameters)
            {
                if (site.Parameters is [var binder] && IsCallSiteArgument(binder) &&
                    owner is GenericInstanceType { GenericArguments: [var delegateType] } typed &&
                    IsTypedCallSite(owner, delegateType) && Matches(site.ReturnType, owner))
                {
                    result = CreateGuestCallSite(vm, typed, args[0]);
                    return true;
                }

                if (IsCallSiteType(owner, CallSiteName) && Matches(site.ReturnType, owner) &&
                    site.Parameters is [{ ParameterType: var type }, var argument] && CapabilityType(type, "System.Type") && IsCallSiteArgument(argument))
                {
                    if (args[0] == null) throw new ArgumentNullException("delegateType");
                    if (args[0] is not BclType reflected) throw new ArgumentException("Expected a runtime delegate type.", "delegateType");
                    var typedSite = MakeContract(reflected.Metadata, CallSiteNamespace, "CallSite`1");
                    result = CreateGuestCallSite(vm, typedSite, args[1]);
                    return true;
                }
            }

            if (target is not GuestCallSite instance || !site.HasThis || site.Parameters.Count != 0 ||
                site.CallingConvention != MethodCallingConvention.Default || site.HasGenericParameters)
            {
                return false;
            }

            if (site.Name == "get_Binder" && IsCallSiteType(owner, CallSiteName) && IsCallSiteType(site.ReturnType, CallSiteBinderName))
            {
                result = instance.Binder;
                return true;
            }

            if (site.Name == "get_Update" && IsTypedCallSite(owner, instance.DelegateType) && Matches(site.ReturnType, instance.DelegateType))
            {
                result = instance.Update;
                return true;
            }
            return false;
        }

        private static GuestCallSite CreateGuestCallSite(ManagedVm vm, GenericInstanceType type, object? binder)
        {
            ArgumentNullException.ThrowIfNull(binder);
            var delegateType = type.GenericArguments[0];
            if (DelegateShape(vm, delegateType) is not { } signature ||
                signature.Parameters is not [var first, ..] || !IsCallSiteType(first, CallSiteName))
            {
                throw new ArgumentException("A call site requires a closed delegate with a CallSite first parameter.");
            }

            if (binder is not GuestObject guest || !vm.IsGuestAssignable(guest.Type, CallSiteBinderType(type)))
            {
                throw new ArgumentException("A call site requires a guest binder.", nameof(binder));
            }

            return new GuestCallSite(type, guest, new BclDelegate(delegateType, new Invocation(null, null, CallSiteUpdate: true)));
        }

        internal static bool TryCallSiteField(ManagedVm vm, TypeReference owner, FieldReference field, object? target,
            bool write, ref object? value)
        {
            if (field.Name != "Target" || owner is not GenericInstanceType { GenericArguments: [var type] } ||
                !IsTypedCallSite(owner, type) || !Matches(vm.ResolveType(field.FieldType, GenericContext.For(owner)), type))
            {
                return false;
            }

            var receiver = target is VmReference reference ? reference.Value : target;
            if (receiver == null) throw new NullReferenceException();
            if (receiver is not GuestCallSite instance || !Matches(instance.DelegateType, type)) return false;
            if (write)
            {
                if (value != null && (value is not BclDelegate callback || !vm.IsGuestAssignable(callback.Type, type)))
                {
                    throw new InvalidCastException();
                }
                instance.Target = (BclDelegate?)value;
            }
            else value = instance.Target;
            return true;
        }

        private static object? InvokeCallSiteUpdate(ManagedVm vm, TypeReference delegateType, object?[] args)
        {
            if (args is not [GuestCallSite instance, ..] || !Matches(instance.DelegateType, delegateType))
            {
                throw new ArgumentException("The update delegate requires a matching call site.");
            }

            var signature = DelegateShape(vm, delegateType)!.Value;
            if (instance.Binder is not { } binder)
            {
                instance.Matched = false;
                return signature.Return.MetadataType == MetadataType.Void ? null : vm.Default(signature.Return, GenericContext.Empty);
            }

            var original = instance.Target;
            var matchmaker = new GuestCallSite(instance.SiteType, null, instance.Update);
            var probeArgs = (object?[])args.Clone();
            probeArgs[0] = matchmaker;

            // Rules call Update on the temporary site to signal a miss without recursively rebinding.
            bool TryRule(BclDelegate rule, out object? value)
            {
                instance.Target = rule;
                matchmaker.Matched = true;
                value = InvokeDelegate(vm, rule, probeArgs);
                return matchmaker.Matched;
            }

            if (instance.Rules != null)
            {
                foreach (var rule in instance.Rules.ToArray())
                {
                    if (!ReferenceEquals(original, rule) && TryRule(rule, out var result))
                    {
                        AddSiteRule(instance.Rules, rule, 10);
                        return result;
                    }
                }
            }

            var cached = BinderRuleList(binder, delegateType);
            foreach (var rule in cached.ToArray())
            {
                if (TryRule(rule, out var result))
                {
                    AddSiteRule(instance.Rules ??= [], rule, 10);
                    AddSiteRule(cached, rule, 128);
                    return result;
                }
            }

            instance.Target = original;
            var bound = BindCallSiteDelegate(vm, instance, binder, signature.Parameters, args);
            if (TryRule(bound, out var boundResult))
            {
                AddSiteRule(instance.Rules ??= [], bound, 10);
                return boundResult;
            }

            instance.Target = original;
            throw new InvalidOperationException("The call-site binder produced a rule that does not match its arguments.");
        }

        private static List<BclDelegate> BinderRuleList(GuestObject binder, TypeReference type)
        {
            var rules = CallSiteBinderRules.GetOrCreateValue(binder);
            string key = ManagedVm.TypeKey(type);
            if (!rules.TryGetValue(key, out var list)) rules.Add(key, list = []);
            return list;
        }

        private static void AddSiteRule(List<BclDelegate> rules, BclDelegate rule, int capacity)
        {
            int index = rules.FindIndex(candidate => ReferenceEquals(candidate, rule));
            if (index >= 0) rules.RemoveAt(index);
            else if (rules.Count == capacity) rules.RemoveAt(rules.Count - 1);
            rules.Insert(0, rule);
        }

        private static BclDelegate BindCallSiteDelegate(ManagedVm vm, GuestCallSite instance, GuestObject receiver,
            TypeReference[] signature, object?[] args)
        {
            var delegateType = instance.DelegateType;
            var module = delegateType.Module;
            var siteType = instance.SiteType;
            var binder = CallSiteBinderType(siteType);
            var method = new MethodReference("BindDelegate", module.TypeSystem.Void, binder)
            {
                HasThis = true,
                CallingConvention = MethodCallingConvention.Generic
            };
            var parameter = new GenericParameter("T", method);
            method.GenericParameters.Add(parameter);
            method.ReturnType = parameter;
            var openSiteType = new GenericInstanceType(siteType.ElementType);
            openSiteType.GenericArguments.Add(parameter);
            method.Parameters.Add(new ParameterDefinition(openSiteType));
            method.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Object)));
            var closed = new GenericInstanceMethod(method);
            closed.GenericArguments.Add(delegateType);

            var values = (object?[])vm.NewArray(module.TypeSystem.Object, GenericContext.Empty, args.Length - 1);
            for (int i = 0; i < values.Length; i++)
            {
                var formal = signature[i + 1];
                var argument = args[i + 1];
                values[i] = formal is ByReferenceType reference
                    ? BoxReflectedValue(((VmReference)argument!).Value, reference.ElementType)
                    : BoxReflectedValue(argument, formal);
            }

            if (vm.Call(closed, GenericContext.Empty, receiver, [instance, values], true) is not BclDelegate rule)
            {
                // A supplied expression library runs its own CallSite<T> and binder methods as guest IL.
                throw new NotSupportedException("This call-site binder requires an expression rule. Include a supported System.Linq.Expressions.dll in the mod package or supply a compatible image through WithLibraries.");
            }

            return rule;
        }

        private static TypeReference CallSiteBinderType(GenericInstanceType type) =>
            new(CallSiteNamespace, "CallSiteBinder", type.Module, type.ElementType.Scope);
    }
}
