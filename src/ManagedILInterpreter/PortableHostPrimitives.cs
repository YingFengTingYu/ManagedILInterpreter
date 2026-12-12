using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ManagedILInterpreter;

internal static class PortableHostGuards
{
    public static void ThrowIfNull([NotNull] object? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
#if NETSTANDARD2_0
        if (argument is null) throw new ArgumentNullException(paramName);
#else
        ArgumentNullException.ThrowIfNull(argument, paramName);
#endif
    }

    public static void ThrowIfNullOrEmpty([NotNull] string? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
#if NETSTANDARD2_0
        ThrowIfNull(argument, paramName);
        if (argument.Length == 0) throw new ArgumentException("The value cannot be an empty string.", paramName);
#else
        ArgumentException.ThrowIfNullOrEmpty(argument, paramName);
#endif
    }

    public static void ThrowIfNullOrWhiteSpace([NotNull] string? argument, [CallerArgumentExpression(nameof(argument))] string? paramName = null)
    {
#if NETSTANDARD2_0
        ThrowIfNull(argument, paramName);
        if (string.IsNullOrWhiteSpace(argument))
            throw new ArgumentException("The value cannot be an empty string or composed entirely of whitespace.", paramName);
#else
        ArgumentException.ThrowIfNullOrWhiteSpace(argument, paramName);
#endif
    }

    public static void ThrowIfNegative<T>(T value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
#if NETSTANDARD2_0
        where T : struct
    {
        PortableArgumentGuard.Check(value, paramName, includeZero: false);
#else
        where T : System.Numerics.INumberBase<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value, paramName);
#endif
    }

    public static void ThrowIfNegativeOrZero<T>(T value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
#if NETSTANDARD2_0
        where T : struct
    {
        PortableArgumentGuard.Check(value, paramName, includeZero: true);
#else
        where T : System.Numerics.INumberBase<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, paramName);
#endif
    }

    public static void ThrowIfGreaterThan<T>(T value, T other, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : IComparable<T>
    {
#if NETSTANDARD2_0
        if (value.CompareTo(other) > 0)
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be less than or equal to '{other}'.");
#else
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, other, paramName);
#endif
    }

    public static void ThrowIfLessThan<T>(T value, T other, [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : IComparable<T>
    {
#if NETSTANDARD2_0
        if (value.CompareTo(other) < 0)
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} ('{value}') must be greater than or equal to '{other}'.");
#else
        ArgumentOutOfRangeException.ThrowIfLessThan(value, other, paramName);
#endif
    }

    public static void ThrowIfDisposed(bool condition, object instance)
    {
#if NETSTANDARD2_0
        if (condition) throw new ObjectDisposedException(instance.GetType().FullName);
#else
        ObjectDisposedException.ThrowIf(condition, instance);
#endif
    }

    [DoesNotReturn]
    public static void Rethrow(Exception exception)
    {
#if NETSTANDARD2_0
        ExceptionDispatchInfo.Capture(exception).Throw();
        throw exception;
#else
        ExceptionDispatchInfo.Throw(exception);
#endif
    }
}

internal static class PortableHostPlatform
{
    public static bool IsWindows() =>
#if NETSTANDARD2_0
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
#else
        OperatingSystem.IsWindows();
#endif

    public static bool IsBrowser() =>
#if NETSTANDARD2_0
        RuntimeInformation.IsOSPlatform(OSPlatform.Create("BROWSER"));
#else
        OperatingSystem.IsBrowser();
#endif

    public static OSPlatform FreeBSD =>
#if NETSTANDARD2_0
        OSPlatform.Create("FREEBSD");
#else
        OSPlatform.FreeBSD;
#endif
}

internal sealed class PortableIdentityComparer : IEqualityComparer<object?>
{
    public static PortableIdentityComparer Instance { get; } = new();
    public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
    public int GetHashCode(object? value) => value is null ? 0 : RuntimeHelpers.GetHashCode(value);
}

internal static class PortableHostBits
{
    public static void CopyInstanceBytes<T>(ref T value, Span<byte> destination) where T : unmanaged
    {
#if NETSTANDARD2_0
        int size = Unsafe.SizeOf<T>();
        if (destination.Length < size) throw new ArgumentException("Destination is too short.", nameof(destination));
        ref byte first = ref Unsafe.As<T, byte>(ref value);
        for (int i = 0; i < size; ++i) destination[i] = Unsafe.Add(ref first, i);
#else
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)).CopyTo(destination);
#endif
    }

    public static void ReplaceInstanceBytes<T>(ref T value, ReadOnlySpan<byte> source) where T : unmanaged
    {
#if NETSTANDARD2_0
        if (source.Length > Unsafe.SizeOf<T>()) throw new ArgumentException("Destination is too short.");
        ref byte first = ref Unsafe.As<T, byte>(ref value);
        for (int i = 0; i < source.Length; ++i) Unsafe.Add(ref first, i) = source[i];
#else
        source.CopyTo(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1)));
#endif
    }

    public static TTo BitCast<TFrom, TTo>(TFrom value) where TFrom : unmanaged where TTo : unmanaged
    {
#if NETSTANDARD2_0
        if (Unsafe.SizeOf<TFrom>() != Unsafe.SizeOf<TTo>()) throw new NotSupportedException();
        return Unsafe.As<TFrom, TTo>(ref value);
#else
        return Unsafe.BitCast<TFrom, TTo>(value);
#endif
    }
}

internal static class PortableHostHash
{
    public static byte[] Sha1(ReadOnlySpan<byte> input)
    {
#if NETSTANDARD2_0
        using var algorithm = SHA1.Create();
        return algorithm.ComputeHash(input.ToArray());
#else
        return SHA1.HashData(input);
#endif
    }

    public static byte[] Sha384(ReadOnlySpan<byte> input)
    {
#if NETSTANDARD2_0
        using var algorithm = SHA384.Create();
        return algorithm.ComputeHash(input.ToArray());
#else
        return SHA384.HashData(input);
#endif
    }

    public static byte[] Sha512(ReadOnlySpan<byte> input)
    {
#if NETSTANDARD2_0
        using var algorithm = SHA512.Create();
        return algorithm.ComputeHash(input.ToArray());
#else
        return SHA512.HashData(input);
#endif
    }

    public static byte[] Sha256(ReadOnlySpan<byte> input)
    {
#if NETSTANDARD2_0
        using var algorithm = SHA256.Create();
        return algorithm.ComputeHash(input.ToArray());
#else
        return SHA256.HashData(input);
#endif
    }

    public static byte[] Md5(ReadOnlySpan<byte> input)
    {
#if NETSTANDARD2_0
        using var algorithm = MD5.Create();
        return algorithm.ComputeHash(input.ToArray());
#else
        return MD5.HashData(input);
#endif
    }

    public static int Md5(ReadOnlySpan<byte> input, Span<byte> destination)
    {
#if NETSTANDARD2_0
        if (destination.Length < 16) throw new ArgumentException("Destination is too short.", nameof(destination));
        Md5(input).AsSpan().CopyTo(destination);
        return 16;
#else
        return MD5.HashData(input, destination);
#endif
    }
}

internal static class PortableHostHex
{
    public static byte[] FromHexString(string s)
    {
#if NETSTANDARD2_0
        PortableHostGuards.ThrowIfNull(s);
        return FromHexString(s.AsSpan());
#else
        return Convert.FromHexString(s);
#endif
    }

    public static byte[] FromHexString(ReadOnlySpan<char> chars)
    {
#if NETSTANDARD2_0
        var decoded = new byte[chars.Length / 2];
        if (FromHexString(chars, decoded, out _, out _) != OperationStatus.Done)
            throw new FormatException("The input is not a valid hexadecimal string.");
        return decoded;
#else
        return Convert.FromHexString(chars);
#endif
    }

    public static OperationStatus FromHexString(ReadOnlySpan<char> chars, Span<byte> destination, out int consumed, out int written)
    {
#if NETSTANDARD2_0
        consumed = written = 0;
        int pairs = chars.Length / 2;
        int limit = Math.Min(pairs, destination.Length);
        OperationStatus status = limit < pairs ? OperationStatus.DestinationTooSmall
            : (chars.Length & 1) != 0 ? OperationStatus.NeedMoreData : OperationStatus.Done;
        while (written < limit)
        {
            int hi = Nibble(chars[consumed]);
            int lo = Nibble(chars[consumed + 1]);
            if ((hi | lo) < 0)
            {
                if (lo < 0) consumed++;
                return OperationStatus.InvalidData;
            }
            destination[written++] = (byte)((hi << 4) | lo);
            consumed += 2;
        }
        return status;
#else
        return Convert.FromHexString(chars, destination, out consumed, out written);
#endif
    }

    private static int Nibble(char c) => c is >= '0' and <= '9' ? c - '0' : (c | 32) is >= 'a' and <= 'f' ? (c | 32) - 'a' + 10 : -1;

    public static string ToHexString(ReadOnlySpan<byte> bytes) => Encode(bytes, lowercase: false);
    public static string ToHexStringLower(ReadOnlySpan<byte> bytes) => Encode(bytes, lowercase: true);

    private static string Encode(ReadOnlySpan<byte> bytes, bool lowercase)
    {
#if NETSTANDARD2_0
        if (bytes.Length == 0) return string.Empty;
        if (bytes.Length > int.MaxValue / 2) throw new ArgumentOutOfRangeException(nameof(bytes));
        var chars = new char[bytes.Length * 2];
        string digits = lowercase ? "0123456789abcdef" : "0123456789ABCDEF";
        for (int i = 0; i < bytes.Length; i++)
        {
            int v = bytes[i];
            chars[2 * i] = digits[v >> 4];
            chars[2 * i + 1] = digits[v & 15];
        }
        return new string(chars);
#else
        return lowercase ? Convert.ToHexStringLower(bytes) : Convert.ToHexString(bytes);
#endif
    }
}
