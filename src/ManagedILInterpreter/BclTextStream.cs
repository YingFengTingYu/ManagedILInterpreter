using System.Text;
using Mono.Cecil;

namespace ManagedILInterpreter
{
    internal static partial class ManagedBcl
    {
        private static bool IsTextStreamMember(string owner, string signature) => signature switch
        {
            "System.Void .ctor(System.IO.Stream)" or "System.Void .ctor(System.IO.Stream,System.Text.Encoding)" or
                "System.IO.Stream get_BaseStream()" => true,
            "System.Void .ctor(System.IO.Stream,System.Boolean)" or
                "System.Void .ctor(System.IO.Stream,System.Text.Encoding,System.Boolean)" or
                "System.Void .ctor(System.IO.Stream,System.Text.Encoding,System.Boolean,System.Int32)" or
                "System.Void .ctor(System.IO.Stream,System.Text.Encoding,System.Boolean,System.Int32,System.Boolean)" or
                "System.Boolean get_EndOfStream()" or "System.Text.Encoding get_CurrentEncoding()" => owner == "System.IO.StreamReader",
            "System.Void .ctor(System.IO.Stream,System.Text.Encoding,System.Int32)" or
                "System.Void .ctor(System.IO.Stream,System.Text.Encoding,System.Int32,System.Boolean)" or
                "System.Text.Encoding get_Encoding()" => owner == "System.IO.StreamWriter",
            _ => false
        };

        private static IFrameworkValue OpenTextStream(ManagedVm vm, MethodReference method, object?[] args)
        {
            var stream = OpenMeteredStream(vm, args[0]);
            var buffer = (IFrameworkValue)args[0]!;
            if (method.DeclaringType.Name == "StreamReader")
            {
                bool detect = args is [_, bool flag] ? flag : args.Length < 3 || (bool)args[2]!;
                int size = args.Length < 4 ? 1024 : (int)args[3]!;
                if (size != -1)
                {
                    CheckLength(size);
                }

                Encoding? encoding = method.Parameters.Count > 1 && method.Parameters[1].ParameterType.FullName == "System.Text.Encoding"
                                    ? (Encoding?)args[1] : Encoding.UTF8;
                var reader = new StreamReader(stream, encoding, detect, size, args.Length == 5 && (bool)args[4]!);
                return new ReaderBuffer(method.DeclaringType, reader, buffer);
            }
            int capacity = args.Length < 3 ? 1024 : (int)args[2]!;
            if (capacity != -1)
            {
                CheckLength(capacity);
            }

            var writer = new StreamWriter(stream, args.Length > 1 ? (Encoding?)args[1] : null,
                            capacity, args.Length == 4 && (bool)args[3]!);
            return new TextBuffer(method.DeclaringType, writer, vm.Profile.CurrentCulture, buffer);
        }
    }
}
