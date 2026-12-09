// Adapted from dotnet/runtime v10.0.15, Microsoft.VisualBasic.Core's ErrObject.vb,
// Conversion.vb and ExceptionUtils.vb. Licensed by the .NET Foundation under the
// MIT license, reproduced in licenses/DotNetRuntime/LICENSE.TXT.
using System.Globalization;
using System.Resources;
using System.Runtime.InteropServices;
using Microsoft.VisualBasic.CompilerServices;

namespace ManagedILInterpreter;

// Per guest VM, not the host's thread-local Information.Err().
internal sealed class PortableVisualBasicError
{
    private const int FacilityMask = 0x1FFF0000, FacilityControl = 0x000A0000;
    private const string InvalidNumber = "Argument '{0}' is not a valid value.";
    private static readonly ResourceManager Messages = new("ManagedILInterpreter.PortableVisualBasicMessages",
        typeof(PortableVisualBasicError).Assembly);
    private Exception? exception;
    private int? number, helpContext;
    private string? description, source, helpFile;
    private bool descriptionSet, sourceSet, helpFileSet;
    private bool clearOnCapture = true;

    public int Erl { get; private set; }
    public Exception? GetException() => exception;

    public int Number
    {
        get => number ?? (exception is null ? 0 : (number = MapNumber(MapException(exception))).Value);
        set => number = MapNumber(value);
    }

    public string? Description
    {
        get
        {
            if (descriptionSet) return description;
            if (exception is null) return "";
            string? message = exception.Message;
            // The exception's overridden getter may mutate this ErrObject.
            if (exception is not null)
            {
                string key = Key(Number);
                if (string.IsNullOrEmpty(message)) message = Message(key);
                else if (string.CompareOrdinal("Exception from HRESULT: 0x", 0, message, 0, Math.Min(message.Length, 26)) == 0)
                    message = Message(key) ?? message;
            }
            return Description = message;
        }
        set { description = value; descriptionSet = true; }
    }

    public string? Source
    {
        get => sourceSet ? source : exception is null ? "" : Source = exception.Source;
        set { source = value; sourceSet = true; }
    }

    public string? HelpFile
    {
        get
        {
            if (helpFileSet) return helpFile;
            if (exception is null) return "";
            ParseHelpLink(exception.HelpLink);
            return helpFile;
        }
        set { helpFile = value; helpFileSet = true; }
    }

    public int HelpContext
    {
        get
        {
            if (helpContext.HasValue) return helpContext.Value;
            if (exception is null) return 0;
            ParseHelpLink(exception.HelpLink);
            return helpContext.GetValueOrDefault();
        }
        set => helpContext = value;
    }

    private void ParseHelpLink(string? link)
    {
        int marker = link?.IndexOf('#') ?? -1;
        if (!helpContext.HasValue) HelpContext = marker < 0 ? 0 : Conversions.ToInteger(link!.Substring(marker + 1));
        if (!helpFileSet) HelpFile = marker < 0 ? link ?? "" : link!.Substring(0, marker);
    }

    public void Clear()
    {
        exception = null;
        number = helpContext = null;
        description = source = helpFile = "";
        descriptionSet = sourceSet = helpFileSet = false;
        Erl = 0;
        clearOnCapture = true;
    }

    public void Capture(Exception? cause, int? line)
    {
        if (!ReferenceEquals(cause, exception))
        {
            if (clearOnCapture) Clear();
            else clearOnCapture = true;
            exception = cause;
        }
        if (line.HasValue) Erl = line.Value;
    }

    public Exception Create(int value)
    {
        Clear();
        Number = value;
        string key = Key(Number);
        string? message = Message(key);
        Clear();
        Number = value;
        if (value == 0) throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, InvalidNumber, "Number"));
        var result = BuildException(Number, message);
        clearOnCapture = false;
        return result;
    }

    // The VM passes the guest assembly's name for an omitted source.
    public void Raise(int value, object sourceValue, object? desc, object? help, object? context)
    {
        if (value == 0) throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, InvalidNumber, "Number"));
        Number = value;
        Source = Conversions.ToString(sourceValue);
        if (help is not null) HelpFile = Conversions.ToString(help);
        if (context is not null) HelpContext = Conversions.ToInteger(context);
        if (desc is not null) Description = Conversions.ToString(desc);
        else if (!descriptionSet) Description = PublicMessage(Number);
        var result = BuildException(Number, description);
        result.Source = source;
        result.HelpLink = helpFile + "#" + Conversions.ToString(helpContext.GetValueOrDefault());
        clearOnCapture = false;
        throw result;
    }

    public static string? ErrorToString(int value)
    {
        if (value >= 65535) throw new ArgumentException(Message("MaxErrNumber"));
        if (value > 0) value |= unchecked((int)0x800A0000);
        if ((value & FacilityMask) == FacilityControl) return PublicMessage(value & 65535);
        return value == 0 ? "" : PublicMessage(95);
    }

    private static string Key(int value) => "ID" + Conversions.ToString(value);
    private static string? Message(string key) => Messages.GetString(key);
    private static string? PublicMessage(int value) => Message(Key(value));
    private static int MapNumber(int value)
    {
        // VB formats this parameterized string without supplying an argument.
        // Preserve its observed FormatException rather than invent a validation result.
        if (value > 65535) throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, InvalidNumber, Array.Empty<object>()), "Number");
        return value < 0 && (value & FacilityMask) == FacilityControl ? value & 65535 : value;
    }

    private static int MapException(Exception e)
    {
        Type type = e.GetType();
        if (type == typeof(IndexOutOfRangeException) || type == typeof(RankException)) return 9;
        if (type == typeof(DivideByZeroException)) return 11;
        if (type == typeof(OverflowException)) return 6;
        if (type == typeof(NotFiniteNumberException)) return ((NotFiniteNumberException)e).OffendingNumber == 0 ? 11 : 6;
        if (type == typeof(NullReferenceException)) return 91;
        if (e is AccessViolationException) return unchecked((int)0x80004003);
        if (type == typeof(InvalidCastException) || type == typeof(NotSupportedException) || type == typeof(FormatException)) return 13;
        if (type == typeof(SEHException)) return 99;
        if (type == typeof(DllNotFoundException) || type == typeof(FileNotFoundException)) return 53;
        if (type == typeof(EntryPointNotFoundException)) return 453;
        if (type == typeof(TypeLoadException)) return 429;
        if (type == typeof(OutOfMemoryException)) return 7;
        if (type == typeof(DirectoryNotFoundException)) return 76;
        if (type == typeof(IOException)) return 57;
        if (e is MissingMemberException) return 438;
        if (e is InvalidOleVariantTypeException) return 458;
        return 5;
    }

    private static Exception BuildException(int value, string? message) => value switch
    {
        3 or 20 or 94 or 100 => new InvalidOperationException(message),
        5 or 446 or 448 or 449 => new ArgumentException(message),
        438 => new MissingMemberException(message),
        6 => new OverflowException(message),
        7 or 14 => new OutOfMemoryException(message),
        9 => new IndexOutOfRangeException(message),
        11 => new DivideByZeroException(message),
        13 => new InvalidCastException(message),
        28 => new StackOverflowException(message),
        48 => new TypeLoadException(message),
        53 or 76 or 432 => new FileNotFoundException(message),
        62 => new EndOfStreamException(message),
        52 or 54 or 55 or 57 or 58 or 59 or 61 or 63 or 67 or 68 or 70 or 71 or 74 or 75 => new IOException(message),
        91 => new NullReferenceException(message),
        422 => new MissingFieldException(message),
        unchecked((int)0x80004003) => new AccessViolationException(),
        _ => new Exception(message)
    };
}
