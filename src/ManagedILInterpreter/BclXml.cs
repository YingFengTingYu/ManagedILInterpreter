using System.Xml;
using System.Xml.Linq;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsLinqXml(TypeReference type) =>
            PackageAssemblies.Scope(type) is { Name: "System.Xml.XDocument" or "System.Xml.Linq" or "System.Private.Xml.Linq" or "netstandard" } scope &&
            PackageAssemblies.IsFramework(scope);

        // No paths, URIs or resolvers. The only input is an existing guest memory stream.
        private static bool TryReadXml(ManagedVm vm, MethodReference method, object? target, object?[] args, out object? result)
        {
            result = null;
            if (method is MethodSpecification || method.HasGenericParameters || method.ExplicitThis ||
                method.CallingConvention != MethodCallingConvention.Default || !IsLinqXml(method.DeclaringType) ||
                method.HasThis != (target != null) || method.Parameters.Count != args.Length ||
                !XmlSignatureType(method.ReturnType) || !method.Parameters.All(p => XmlSignatureType(p.ParameterType)))
                return false;

            switch (method.FullName)
            {
                case "System.Xml.Linq.XElement System.Xml.Linq.XElement::Load(System.IO.Stream)" when !method.HasThis:
                    if (args[0] == null) throw new ArgumentNullException("stream");
                    if (args[0] is not MemoryBuffer buffer) return false;
                    var input = buffer.Stream;
                    vm.ChargeBlock(checked((int)Math.Max(0, input.Length - input.Position)));
                    using (var reader = XmlReader.Create(input, new XmlReaderSettings {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersInDocument = MaxCollectionLength
                    }))
                        result = XElement.Load(reader);
                    return true;
                case "System.Xml.Linq.XName System.Xml.Linq.XName::op_Implicit(System.String)" when !method.HasThis:
                    result = (XName?)(string?)args[0];
                    return true;
                case "System.Xml.Linq.XAttribute System.Xml.Linq.XElement::Attribute(System.Xml.Linq.XName)" when target is XElement parent:
                    result = parent.Attribute((XName?)args[0]!);
                    return true;
                case "System.Int32 System.Xml.Linq.XAttribute::op_Explicit(System.Xml.Linq.XAttribute)" when !method.HasThis:
                    result = (int)(XAttribute)args[0]!;
                    return true;
                case "System.Xml.Linq.XElement System.Xml.Linq.XContainer::Element(System.Xml.Linq.XName)" when target is XContainer container:
                    result = container.Element((XName?)args[0]!);
                    return true;
                case "System.String System.Xml.Linq.XElement::get_Value()" when target is XElement element:
                    result = element.Value;
                    return true;
                default: return false;
            }

            static bool XmlSignatureType(TypeReference type) =>
                type.Namespace == "System.Xml.Linq" ? IsLinqXml(type) : ScalarPlatformType(type);
        }
    }
}
