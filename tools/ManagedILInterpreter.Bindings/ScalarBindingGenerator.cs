using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace ManagedILInterpreter.Bindings
{
    [Generator]
    public sealed class ScalarBindingGenerator : IIncrementalGenerator
    {
        private static readonly DiagnosticDescriptor InvalidDeclaration = new("WMOD001", "Invalid BCL binding",
            "{0}", "ManagedILInterpreter", DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var manifest = context.AdditionalTextsProvider.Where(file => Path.GetFileName(file.Path) == "BclBindings.txt")
                .Select((file, token) => file.GetText(token)?.ToString() ?? "");
            context.RegisterSourceOutput(manifest.Combine(context.CompilationProvider), (output, input) =>
                Generate(output, input.Right, input.Left));
        }

        private static void Generate(SourceProductionContext output, Compilation compilation, string manifest)
        {
            var declarations = new SortedDictionary<string, OwnerBindings>(StringComparer.Ordinal);
            var constants = compilation.SyntaxTrees.FirstOrDefault()?.Options.PreprocessorSymbolNames;
            bool portableBits = compilation.GetTypeByMetadataName("System.Numerics.BitOperations") is null ||
                constants?.Contains("MANAGEDIL_PORTABLE_BITS") == true;
            // A focused modern-host probe can exercise the portable 128-bit binder.
            // It leaves Half's native method table alone until that table has every member.
            bool forceWideInteger = constants?.Contains("MANAGEDIL_PORTABLE_WIDE_STORAGE") == true;
            bool portableOverloads = compilation.GetTypeByMetadataName("System.Half") is null ||
                constants?.Contains("MANAGEDIL_PORTABLE_OVERLOADS") == true;
            var sources = new StringBuilder();
            foreach (var raw in manifest.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                var parts = line.Split('|');
                var ownerName = parts[0].Trim();
                var hostOwner = compilation.GetTypeByMetadataName(ownerName);
                var portableOwner = ownerName switch
                {
                    "System.Text.Rune" => "ManagedILInterpreter.PortableRune",
                    "System.Numerics.BitOperations" when portableBits => "ManagedILInterpreter.PortableBitOperations",
                    "System.Half" when hostOwner is null => "ManagedILInterpreter.PortableHalf",
                    "System.Int128" when hostOwner is null || forceWideInteger => "ManagedILInterpreter.PortableInt128",
                    "System.UInt128" when hostOwner is null || forceWideInteger => "ManagedILInterpreter.PortableUInt128",
                    "System.MathF" when hostOwner is null => "ManagedILInterpreter.PortableScalar.MathFBits",
                    _ => null
                };
                var owner = (portableOwner is null ? null : compilation.GetTypeByMetadataName(portableOwner)) ?? hostOwner;
                var supplement = ownerName switch
                {
                    "System.String" when portableOverloads => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableStringOverloads"),
                    "System.Text.Encoding" when portableOverloads => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableEncodingOverloads"),
                    "System.DateTime" when portableOverloads => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableDateTimeOverloads"),
                    "System.DateTimeOffset" when portableOverloads => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableDateTimeOffsetOverloads"),
                    "System.Globalization.CultureInfo" when portableOverloads =>
                        compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableCultureOverload"),
                    "System.Buffers.Binary.BinaryPrimitives" when portableOverloads || forceWideInteger =>
                        compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableEndianOverloads"),
                    "System.BitConverter" when compilation.GetTypeByMetadataName("System.Half") is null || forceWideInteger =>
                        compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableBitConverter"),
                    "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32" or
                        "System.Int64" or "System.UInt64" or "System.Char" or "System.Single" or "System.Double" or "System.Decimal"
                        when portableBits => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableScalar." +
                            ownerName.Substring("System.".Length) + "Bits"),
                    "System.Guid" or "System.TimeSpan" or "System.Math" or "System.MathF" => compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableScalar." +
                        ownerName.Substring("System.".Length) + "Bits"),
                    _ => null
                };
                if (parts.Length != 2 || owner is null ||
                    declarations.ContainsKey(ownerName))
                {
                    output.ReportDiagnostic(Diagnostic.Create(InvalidDeclaration, Location.None, "Invalid or repeated owner: " + line));
                    continue;
                }
                var methods = new List<Binding>();
                declarations.Add(ownerName, new OwnerBindings(owner.IsValueType, methods));
                foreach (var name in parts[1].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var decimalRound = ownerName == "System.Decimal" && name == "Round" &&
                        (portableOverloads || constants?.Contains("MANAGEDIL_PORTABLE_DECIMAL") == true) ?
                        compilation.GetTypeByMetadataName("ManagedILInterpreter.PortableDecimalNumber") : null;
                    var helpers = new[] { decimalRound, supplement }.Where(type => type != null).Distinct<INamedTypeSymbol?>(SymbolEqualityComparer.Default)
                        .SelectMany(type => type!.GetMembers(name == ".ctor" ? "Construct" : name)
                            .Concat(name == ".ctor" ? Enumerable.Empty<ISymbol>() : type.GetMembers(name + "_Instance")))
                        .OfType<IMethodSymbol>().Where(m => Eligible(m) && m.IsStatic)
                        .Select(m => new Binding(ownerName, m, name, helper: true));
                    var members = helpers.Concat(owner.GetMembers(name).OfType<IMethodSymbol>().Where(Eligible)
                            .Select(m => new Binding(ownerName, m, m.MetadataName, helper: false)))
                        .GroupBy(Signature, StringComparer.Ordinal).Select(group => group.First()).ToArray();
                    if (members.Length == 0 || methods.Any(m => m.Name == name))
                    {
                        output.ReportDiagnostic(Diagnostic.Create(InvalidDeclaration, Location.None,
                            "Missing, unsupported or repeated member: " + ownerName + "." + name));
                        continue;
                    }
                    methods.AddRange(members);
                }
            }

            sources.AppendLine("// <auto-generated/>").AppendLine("#nullable enable")
                .AppendLine("using Mono.Cecil;").AppendLine("namespace ManagedILInterpreter;")
                .AppendLine("internal static partial class ManagedBcl {")
                .AppendLine("    private static bool TryGeneratedScalar(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result) {")
                .AppendLine("        result = null;")
                .AppendLine("        switch (method.DeclaringType.FullName) {");
            foreach (var owner in declarations.Keys)
            {
                sources.Append("            case \"").Append(owner).Append("\": return ValidScalarSignature(method) && Bind")
                    .Append(owner.Replace(".", "")).AppendLine("(vm, method, target, args, construct, out result);");
            }
            sources.AppendLine("            default: return false;").AppendLine("        }").AppendLine("    }");
            EmitMetadata(sources, declarations);
            foreach (var declaration in declarations)
            {
                sources.Append("    private static bool Bind").Append(declaration.Key.Replace(".", ""))
                    .AppendLine("(ManagedVm vm, MethodReference method, object? target, object?[] args, bool construct, out object? result) {")
                    .AppendLine("        result = null;").AppendLine("        switch (vm.ScalarSignature(method)) {");
                foreach (var method in declaration.Value.Methods.OrderBy(Signature, StringComparer.Ordinal))
                {
                    EmitCall(sources, method);
                }
                sources.AppendLine("            default: return false;").AppendLine("        }").AppendLine("    }");
            }
            sources.AppendLine("}");
            output.AddSource("ScalarBindings.g.cs", SourceText.From(sources.ToString(), Encoding.UTF8));
        }

        private static bool Eligible(IMethodSymbol method) =>
            method.DeclaredAccessibility == Accessibility.Public && !method.IsImplicitlyDeclared && !method.IsGenericMethod && !method.ReturnsByRef &&
            !method.ReturnsByRefReadonly && method.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet or
                MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.Constructor &&
            (method.MethodKind == MethodKind.Constructor || SupportedType(method.ReturnType)) &&
            method.Parameters.All(p => p.RefKind is RefKind.None or RefKind.Ref or RefKind.Out && SupportedType(p.Type));

        // Keep this set deliberately small. Extending it requires defining the VM representation,
        // including initobj, boxing, arrays and signatures, before admitting overloads using it.
        private static bool SupportedType(ITypeSymbol type) => MetadataName(type) is
            "System.Boolean" or "System.Char" or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or
            "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.IntPtr" or "System.UIntPtr" or
            "System.Single" or "System.Double" or "System.Decimal" or "System.Half" or "System.Int128" or "System.UInt128" or
            "System.String" or "System.Guid" or "System.TimeSpan" or
            "System.MidpointRounding" or "System.StringComparison" or "System.StringSplitOptions" or "System.Text.NormalizationForm" or
            "System.Text.Encoding" or "System.Text.Rune" or "System.Byte[]" or "System.Char[]" or "System.Int32[]" or "System.String[]" or
            "System.DateTime" or "System.DateTimeOffset" or "System.DateTimeKind" or "System.DayOfWeek" or "System.Globalization.CalendarWeekRule" or
            "System.Globalization.CultureInfo" or "System.Globalization.CultureInfo[]" or "System.Globalization.CultureTypes" or
            "System.Globalization.NumberFormatInfo" or "System.Globalization.DateTimeFormatInfo";

        private static string MetadataName(ITypeSymbol type) => type is IArrayTypeSymbol { Rank: 1 } array
            ? MetadataName(array.ElementType) + "[]" :
            HostTypeName(type) switch
            {
                "ManagedILInterpreter.PortableRune" => "System.Text.Rune",
                "ManagedILInterpreter.PortableBitOperations" => "System.Numerics.BitOperations",
                "ManagedILInterpreter.PortableHalf" => "System.Half",
                "ManagedILInterpreter.PortableInt128" => "System.Int128",
                "ManagedILInterpreter.PortableUInt128" => "System.UInt128",
                "ManagedILInterpreter.PortableBitConverter" => "System.BitConverter",
                var name when name.StartsWith("ManagedILInterpreter.PortableScalar.", StringComparison.Ordinal) &&
                    name.EndsWith("Bits", StringComparison.Ordinal) =>
                    "System." + name.Substring("ManagedILInterpreter.PortableScalar.".Length,
                        name.Length - "ManagedILInterpreter.PortableScalar.".Length - "Bits".Length),
                var name => name
            };

        private static string HostTypeName(ITypeSymbol type) => type is IArrayTypeSymbol { Rank: 1 } array
            ? HostTypeName(array.ElementType) + "[]" : type.ContainingNamespace + "." + type.MetadataName;

        private sealed class OwnerBindings(bool isValueType, List<Binding> methods)
        {
            public bool IsValueType { get; } = isValueType;
            public List<Binding> Methods { get; } = methods;
        }

        // Helpers retain the guest shape, even when a receiver becomes a host
        // parameter or a value constructor becomes a factory method.
        private sealed class Binding(string owner, IMethodSymbol method, string name, bool helper)
        {
            public string Owner { get; } = owner;
            public IMethodSymbol Method { get; } = method;
            public string Name { get; } = name;
            public bool IsHelper { get; } = helper;
            public bool Constructor => Name == ".ctor";
            public bool HelperInstance => IsHelper && Method.Name.EndsWith("_Instance", StringComparison.Ordinal);
            public bool IsStatic => Method.IsStatic && !Constructor && !HelperInstance;
            public bool PropertyGet => Method.MethodKind == MethodKind.PropertyGet ||
                (IsHelper && Name.StartsWith("get_", StringComparison.Ordinal));
            public bool ValueType => Constructor && (IsHelper ? Method.ReturnType.IsValueType : Method.ContainingType.IsValueType);
            public IEnumerable<IParameterSymbol> Parameters => Method.Parameters.Skip(HelperInstance ? 1 : 0);
        }

        private static string Signature(Binding binding) =>
            (binding.Constructor ? "System.Void" : MetadataName(binding.Method.ReturnType)) + " " +
            binding.Owner + "::" + binding.Name + "(" +
            string.Join(",", binding.Parameters.Select(p => MetadataName(p.Type) + (p.RefKind != RefKind.None ? "&" : ""))) + ")";

        // Rows use only compiler-provided names. Keep a compact string per owner so AOT
        // builds do not construct hundreds of arrays, Cecil objects and delegates on startup.
        private static void EmitMetadata(StringBuilder source, SortedDictionary<string, OwnerBindings> declarations)
        {
            var enums = declarations.Values.SelectMany(owner => owner.Methods).SelectMany(m =>
                m.Parameters.Select(p => p.Type).Concat(new[] { m.Method.ReturnType })).Where(t => t.TypeKind == TypeKind.Enum)
                .Select(MetadataName).Concat(new[] { "System.Runtime.InteropServices.LayoutKind", "System.Runtime.InteropServices.CharSet",
                    "System.Reflection.MemberTypes" })
                .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
            source.Append("    private static bool IsGeneratedEnum(string name) => ")
                .Append(enums.Length == 0 ? "false" : "name is " + string.Join(" or ", enums.Select(n => "\"" + n + "\""))).AppendLine(";");
            source.AppendLine("    private static string? FormatGeneratedEnum(string name, int value, string? format) => name switch {");
            foreach (var name in enums)
            {
                source.Append("        \"").Append(name).Append("\" => ((global::").Append(name.Replace('+', '.'))
                                .AppendLine(")value).ToString(format),");
            }

            source.AppendLine("        _ => null };");
            source.AppendLine("    private static readonly (string Name, bool ValueType)[] GeneratedOwners = [");
            foreach (var group in declarations)
            {
                if (group.Value.Methods.Count != 0)
                {
                    source.Append("        (\"").Append(group.Key).Append("\", ").Append(group.Value.IsValueType ? "true" : "false").AppendLine("),");
                }
            }
            source.AppendLine("    ];");
            source.AppendLine("    private static string? GeneratedMemberRows(string owner) => owner switch {");
            foreach (var group in declarations)
            {
                source.Append("        \"").Append(group.Key).Append("\" => ");
                var rows = new List<string>();
                foreach (var binding in group.Value.Methods.OrderBy(Signature, StringComparer.Ordinal))
                {
                    var method = binding.Method;
                    var flags = (binding.IsStatic ? "s" : "i") +
                        (binding.PropertyGet ? "p" : "-") +
                        (method.IsVirtual || method.IsOverride || method.IsAbstract ? "v" : "-");
                    var columns = new List<string> { flags, binding.Name, binding.Constructor ? "vSystem.Void" : TypeCode(method.ReturnType) };
                    foreach (var p in binding.Parameters)
                    {
                        var kind = p.RefKind == RefKind.Out ? "o" : p.RefKind == RefKind.Ref ? "r" : "-";
                        columns.Add(kind + TypeCode(p.Type));
                        columns.Add(p.Name + (p.IsOptional ? "=" + (p.HasExplicitDefaultValue ? EncodeDefault(p.ExplicitDefaultValue) : "?") : ""));
                    }
                    rows.Add(string.Join(" ", columns));
                }
                source.Append('"').Append(string.Join("\\n", rows)).AppendLine("\",");
            }
            source.AppendLine("        _ => null };");
        }

        private static string TypeCode(ITypeSymbol type) => type is IArrayTypeSymbol array ? TypeCode(array.ElementType) + "[]" :
            (type.TypeKind == TypeKind.Enum ? "e" : type.IsValueType ? "v" : "c") + MetadataName(type);

        private static string EncodeDefault(object? constant) => constant switch
        {
            null => "n",
            string s => "s" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s)),
            char c => "c" + ((int)c).ToString(System.Globalization.CultureInfo.InvariantCulture),
            bool b => b ? "t" : "f",
            _ => "v" + Convert.ToString(constant, System.Globalization.CultureInfo.InvariantCulture)
        };

        private static void EmitCall(StringBuilder source, Binding binding)
        {
            var method = binding.Method;
            var guestParameters = binding.Parameters.ToArray();
            bool constructor = binding.Constructor;
            var type = "global::" + HostTypeName(method.ContainingType);
            source.Append("            case \"").Append(Signature(binding)).Append("\" when ")
                .Append(binding.IsStatic ? "!method.HasThis" : "method.HasThis")
                .AppendLine(constructor ? binding.ValueType ? " && (construct || target is VmReference): {" :
                    " && construct: {" : " && !construct: {");
            var arguments = guestParameters.Select((p, i) =>
            {
                if (p.RefKind == RefKind.Out)
                {
                    return "out var output" + i;
                }

                string cast = "(global::" + HostTypeName(p.Type) + ")";
                if (p.RefKind == RefKind.Ref)
                {
                    source.Append("                var output").Append(i).Append(" = ").Append(cast)
                        .Append(p.Type.TypeKind == TypeKind.Enum ? "(int)" : "").Append("((VmReference)args[").Append(i).AppendLine("]!).Value!;");
                    return "ref output" + i;
                }
                return cast + (p.Type.TypeKind == TypeKind.Enum ? "(int)" : "") + "args[" + i + "]!";
            }).ToArray();
            string receiver = method.IsStatic ? type : "((" + type + ")target!)";
            string parameters = "(" + string.Join(", ", arguments) + ")";
            bool checkedOperator = method.MetadataName.StartsWith("op_Checked", StringComparison.Ordinal);
            string operation = checkedOperator ? "op_" + method.MetadataName.Substring("op_Checked".Length) : method.MetadataName;
            if (method.MethodKind == MethodKind.UserDefinedOperator && operation is "op_Increment" or "op_Decrement")
            {
                source.Append("                var operand = ").Append(arguments[0]).AppendLine(";");
                arguments[0] = "operand";
            }
            string call = binding.IsHelper
                ? type + "." + method.Name + "(" + string.Join(", ", binding.HelperInstance
                    ? new[] { "(global::" + HostTypeName(method.Parameters[0].Type) + ")target!" }.Concat(arguments)
                    : arguments) + ")"
                : method.MethodKind switch
            {
                MethodKind.Constructor => "new " + type + parameters,
                MethodKind.PropertyGet => receiver + "." + method.AssociatedSymbol!.Name,
                MethodKind.Conversion => "(global::" + HostTypeName(method.ReturnType) + ")" + arguments[0],
                MethodKind.UserDefinedOperator => arguments.Length == 1 ? Operator(operation) + arguments[0] :
                    arguments[0] + " " + Operator(operation) + " " + arguments[1],
                _ => receiver + "." + method.Name + parameters
            };
            if (method.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
            {
                call = (checkedOperator ? "checked(" : "unchecked(") + call + ")";
            }
            if (method.ContainingType.SpecialType == SpecialType.System_String &&
                InvariantStringCall(method, receiver, arguments) is { } invariantCall)
            {
                call = "(vm.Profile.InvariantGlobalization ? " + invariantCall + " : " + call + ")";
            }

            if (binding.IsHelper && binding.Owner == "System.String" && binding.HelperInstance &&
                guestParameters.Length != 0 && MetadataName(guestParameters[guestParameters.Length - 1].Type) == "System.StringComparison")
            {
                var mapped = (string[])arguments.Clone();
                mapped[mapped.Length - 1] = "InvariantComparison(" + mapped[mapped.Length - 1] + ")";
                string helperReceiver = "(global::System.String)target!";
                string invariantHelper = type + "." + method.Name + "(" + string.Join(", ", new[] { helperReceiver }.Concat(mapped)) + ")";
                call = "(vm.Profile.InvariantGlobalization ? " + invariantHelper + " : " + call + ")";
            }

            if (method.ReturnType is IArrayTypeSymbol)
            {
                call = "vm.TrackScalarArray((ArrayType)method.ReturnType, " + call + ")";
            }
            if (method.ReturnType.TypeKind == TypeKind.Enum)
            {
                call = "(int)(" + call + ")";
            }

            source.Append("                result = ").Append(call).AppendLine(";");
            for (var i = 0; i < guestParameters.Length; i++)
            {
                if (guestParameters[i].RefKind is RefKind.Out or RefKind.Ref)
                {
                    source.Append("                ((VmReference)args[").Append(i).Append("]!).Value = output").Append(i).AppendLine(";");
                }
            }
            if (constructor && binding.ValueType)
            {
                source.AppendLine("                if (!construct) { ((VmReference)target!).Value = result; result = null; }");
            }

            source.AppendLine("                return true;").AppendLine("            }");
        }

        // The selected overload remains an exact metadata match. Only the guest's string
        // operation changes. The game thread's current culture is never modified.
        private static string? InvariantStringCall(IMethodSymbol method, string receiver, string[] arguments)
        {
            if (method.Name is "ToUpper" or "ToLower" && arguments.Length == 0)
            {
                return receiver + "." + method.Name + "Invariant()";
            }

            if (method.Name == "Normalize")
            {
                return "InvariantNormalize(" + receiver + (arguments.Length == 0 ? "" : ", " + arguments[0]) + ")";
            }

            var parameters = method.Parameters;
            if (parameters.Length == 0)
            {
                return null;
            }

            if (MetadataName(parameters[parameters.Length - 1].Type) == "System.StringComparison")
            {
                var mapped = (string[])arguments.Clone();
                mapped[mapped.Length - 1] = "InvariantComparison(" + mapped[mapped.Length - 1] + ")";
                return receiver + "." + method.Name + "(" + string.Join(", ", mapped) + ")";
            }
            if (method.Name is not ("Compare" or "StartsWith" or "EndsWith" or "IndexOf" or "LastIndexOf") ||
                parameters[0].Type.SpecialType != SpecialType.System_String)
            {
                return null;
            }

            int count = arguments.Length;
            if (MetadataName(parameters[count - 1].Type) == "System.Globalization.CultureInfo")
            {
                count--;
            }

            const string comparison = "global::System.StringComparison.";
            string mode = comparison + "Ordinal";
            if (parameters[count - 1].Type.SpecialType == SpecialType.System_Boolean)
            {
                mode = "(" + arguments[--count] + " ? " + comparison + "OrdinalIgnoreCase : " + mode + ")";
            }
            return receiver + "." + method.Name + "(" + string.Join(", ", arguments.Take(count)) + ", " + mode + ")";
        }

        private static string Operator(string name) => name switch
        {
            "op_Equality" => "==",
            "op_Inequality" => "!=",
            "op_LessThan" => "<",
            "op_GreaterThan" => ">",
            "op_LessThanOrEqual" => "<=",
            "op_GreaterThanOrEqual" => ">=",
            "op_Addition" or "op_UnaryPlus" => "+",
            "op_Subtraction" or "op_UnaryNegation" => "-",
            "op_Multiply" => "*",
            "op_Division" => "/",
            "op_Modulus" => "%",
            "op_Increment" => "++",
            "op_Decrement" => "--",
            "op_BitwiseAnd" => "&",
            "op_BitwiseOr" => "|",
            "op_ExclusiveOr" => "^",
            "op_OnesComplement" => "~",
            "op_LeftShift" => "<<",
            "op_RightShift" => ">>",
            "op_UnsignedRightShift" => ">>>",
            _ => throw new InvalidOperationException("Unknown operator: " + name)
        };
    }
}
