using System.Buffers.Binary;
using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter;

internal sealed partial class CoreClr11Bindings
{
    private string ReadLocaleName(object? input)
    {
        if (input == null || Equals(input, (nint)0)) return string.Empty;
        var data = Vm.AsPointer(input);
        return Vm.ReadUtf16Memory(data, Vm.TerminatedLength(data, chars: true));
    }

    private object? LocaleTable(string member, params object?[] arguments)
    {
        var function = Vm.Assemblies.CoreType("System.Globalization.IcuLocaleData").Methods.Single(m => m.Name == member);
        return Vm.Call(function, GenericContext.Empty, null, arguments);
    }

    private int WriteLocaleName(string text, object? destination, int capacity)
    {
        int count = text.Length + 1;
        if (capacity == 0) return count;
        if (capacity < count) { lastSystemError = 122; return 0; }
        Vm.AsPointer(destination).Access(Encoding.Unicode.GetBytes(text + "\0"), true);
        return count;
    }

    private int LocaleInfo(MethodDefinition method, object?[] args)
    {
        string name = ReadLocaleName(args[0]);
        uint field = (uint)args[1]! & ~0x80000000u; // LOCALE_NOUSEROVERRIDE
        int capacity = (int)args[3]!;
        if (name.Length == 0 && field == 92) return WriteLocaleName("", args[2], capacity);

        // This portable NLS service accepts language and language-region identities from
        // the pinned CoreLib's locale table. Script, sort and custom locales need more data.
        var parts = name.Split('-');
        if (parts.Length is < 1 or > 2 || parts[0].Length is < 2 or > 3 ||
            !parts[0].All(char.IsAsciiLetter) || parts.Length == 2 && (parts[1].Length != 2 || !parts[1].All(char.IsAsciiLetter)))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"NLS locale '{name}'");
        string language = parts[0].ToLowerInvariant();
        string canonical = parts.Length == 1 ? language : language + "-" + parts[1].ToUpperInvariant();
        int lcid = (int)LocaleTable("GetLocaleDataNumericPart", canonical, 0)!;
        if (lcid <= 0) { lastSystemError = 87; return 0; }
        switch (field)
        {
            case 92: // LOCALE_SNAME
                return WriteLocaleName(canonical, args[2], capacity);
            case 109: // LOCALE_SPARENT
                if (parts.Length == 2 && (int)LocaleTable("GetLocaleDataNumericPart", language, 0)! != (lcid & 0x3ff))
                    throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"NLS parent locale for '{name}'");
                return WriteLocaleName(parts.Length == 1 ? "" : language, args[2], capacity);
            case 0x20000071: // LOCALE_INEUTRAL | LOCALE_RETURN_NUMBER
            case 0x20000001: // LOCALE_ILANGUAGE | LOCALE_RETURN_NUMBER
                if (capacity == 0) return 2;
                if (capacity < 2) { lastSystemError = 122; return 0; }
                var value = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(value, field == 0x20000001 ? lcid : parts.Length == 1 ? 1 : 0);
                Vm.AsPointer(args[2]).Access(value, true);
                return 2;
            default:
                throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"NLS field 0x{field:X} for '{name}'");
        }
    }

    private int MapLocaleString(MethodDefinition method, object?[] args)
    {
        uint flags = (uint)args[1]!;
        if (flags == 0x20000000) return 0; // No native sort handles in this runtime.
        uint casing = flags & ~0x01000000u;
        string locale = ReadLocaleName(args[0]);
        if (casing is not (0x100 or 0x200) || locale.Length > 0 ||
            !Equals(args[8], (nint)0))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"NLS string mapping for '{locale}', flags 0x{flags:X}");
        int length = (int)args[3]!;
        if (length <= 0 || length > (int)args[5]!) { lastSystemError = 87; return 0; }
        string input = Vm.ReadUtf16Memory(Vm.AsPointer(args[2]), length);
        var transform = Vm.Assemblies.CoreType("System.Globalization.InvariantModeCasing").Methods.Single(m =>
            m.Name == (casing == 0x100 ? "ToLower" : "ToUpper") && m.Parameters is [{ ParameterType.MetadataType: MetadataType.String }]);
        var output = (string)Vm.Call(transform, GenericContext.Empty, null, [input])!;
        if (output.Length != length) throw new VmFaultException("Invalid invariant case conversion length.");
        var bytes = new byte[checked(output.Length * sizeof(char))];
        for (int i = 0; i < output.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * sizeof(char)), output[i]);
        Vm.AsPointer(args[4]).Access(bytes, true);
        return output.Length;
    }

    private int CompareLocaleStrings(MethodDefinition method, object?[] args)
    {
        string locale = ReadLocaleName(args[0]);
        uint flags = (uint)args[1]!;
        if (locale.Length != 0 || flags is not (0x08000000 or 0x08000001) || !Equals(args[8], (nint)0))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, $"NLS comparison for '{locale}', flags 0x{flags:X}");

        string left = Vm.ReadUtf16Memory(Vm.AsPointer(args[2]), (int)args[3]!);
        string right = Vm.ReadUtf16Memory(Vm.AsPointer(args[4]), (int)args[5]!);
        // Invariant Windows NLS primary order for printable ASCII. Apostrophe
        // and hyphen use separate word-sort rules and are excluded here.
        const string weights = " !\"#$%&()*,./:;?@[\\]^_`{|}~+<=>0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        static int Weight(char value) => char.IsAscii(value) ? weights.IndexOf(char.ToUpperInvariant(value)) : -1;
        if (left.Any(c => Weight(c) < 0) || right.Any(c => Weight(c) < 0))
            throw Vm.FrameworkFailure(method, IlExecutionKind.Unimplemented, "NLS collation outside supported invariant ASCII characters");

        // Case only breaks a tie after comparing all primary weights.
        int length = Math.Min(left.Length, right.Length);
        int compare = 0;
        for (int i = 0; i < length && compare == 0; i++)
            compare = Weight(left[i]).CompareTo(Weight(right[i]));
        if (compare == 0) compare = left.Length.CompareTo(right.Length);
        if (compare == 0 && flags == 0x08000000)
            compare = -string.CompareOrdinal(left, right);
        return 2 + Math.Sign(compare);
    }
}
