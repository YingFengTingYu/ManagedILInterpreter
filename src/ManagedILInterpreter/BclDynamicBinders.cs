using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        internal const string ConvertBinderName = "System.Dynamic.ConvertBinder";
        internal const string GetMemberBinderName = "System.Dynamic.GetMemberBinder";
        internal const string SetMemberBinderName = "System.Dynamic.SetMemberBinder";

        private sealed record DynamicBinderState(string Owner, BclType? ConversionType, string? MemberName, bool Flag);
        private static readonly PortableResettableWeakTable<GuestObject, DynamicBinderState> DynamicBinders = new();

        private static bool TryDynamicBinder(ManagedVm vm, MethodReference site, object? target, object?[] args, out object? result)
        {
            result = null;
            var owner = site.DeclaringType;
            var name = owner.FullName;
            if (name is not (ConvertBinderName or GetMemberBinderName or SetMemberBinderName or DynamicMetaObjectBinderName) ||
                !CapabilityType(owner, name, "System.Linq.Expressions") || !site.HasThis || site.ExplicitThis ||
                site.CallingConvention != MethodCallingConvention.Default || site.HasGenericParameters ||
                target is not GuestObject binder || !vm.IsGuestAssignable(binder.Type, owner))
            {
                return false;
            }

            if (site.Name == ".ctor" && site.ReturnType.MetadataType == MetadataType.Void &&
                site.Parameters is [{ ParameterType: var input }, { ParameterType.MetadataType: MetadataType.Boolean }])
            {
                if (name == ConvertBinderName && CapabilityType(input, "System.Type"))
                {
                    if (args[0] == null) throw new ArgumentNullException("type");
                    if (args[0] is not BclType type) throw new ArgumentException("Expected a runtime type.", "type");
                    DynamicBinders.AddOrUpdate(binder, new(name, type, null, (bool)args[1]!));
                    return true;
                }

                if (name is GetMemberBinderName or SetMemberBinderName && input.MetadataType == MetadataType.String)
                {
                    var member = (string?)args[0] ?? throw new ArgumentNullException("name");
                    DynamicBinders.AddOrUpdate(binder, new(name, null, member, (bool)args[1]!));
                    return true;
                }
            }

            if (site.Parameters.Count != 0) return false;
            DynamicBinders.TryGetValue(binder, out var data);
            if (site.Name == "get_ReturnType" && CapabilityType(site.ReturnType, "System.Type"))
            {
                result = data?.ConversionType ?? new BclType(site.Module.TypeSystem.Object);
                return true;
            }

            if (data?.Owner != name) return false;
            switch (site.Name, name, site.ReturnType.MetadataType)
            {
                case ("get_Type", ConvertBinderName, _) when CapabilityType(site.ReturnType, "System.Type"):
                    result = data.ConversionType; return true;
                case ("get_Explicit", ConvertBinderName, MetadataType.Boolean):
                case ("get_IgnoreCase", GetMemberBinderName or SetMemberBinderName, MetadataType.Boolean):
                    result = data.Flag; return true;
                case ("get_Name", GetMemberBinderName or SetMemberBinderName, MetadataType.String):
                    result = data.MemberName; return true;
                default: return false;
            }
        }
    }
}
