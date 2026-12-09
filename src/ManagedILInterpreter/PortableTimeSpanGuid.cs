// Compatibility behavior based on .NET Runtime v10.0.0, TimeSpan.cs and Guid.cs.
// Copyright (c) .NET Foundation and Contributors. Licensed under the MIT license.
using System;
using System.Numerics;

namespace ManagedILInterpreter.PortableScalar;

#if NETSTANDARD2_0 || MANAGEDIL_PORTABLE_DURATION
internal static class TimeSpanBits
{
    private const long TicksPerMicrosecond = 10;
    private const long MicrosPerMillisecond = 1_000;
    private const long MicrosPerSecond = 1_000_000;
    private const long MicrosPerMinute = 60 * MicrosPerSecond;
    private const long MicrosPerHour = 60 * MicrosPerMinute;
    private const long MicrosPerDay = 24 * MicrosPerHour;

    public static TimeSpan Construct(int days, int hours, int minutes, int seconds) =>
        Construct(days, hours, minutes, seconds, 0, 0);
    public static TimeSpan Construct(int days, int hours, int minutes, int seconds, int milliseconds) =>
        Construct(days, hours, minutes, seconds, milliseconds, 0);

    // The .NET 10 six-argument constructor accumulates in Int64, unlike the factories.
    public static TimeSpan Construct(int days, int hours, int minutes, int seconds, int milliseconds, int microseconds) =>
        FromMicroseconds(unchecked(days * MicrosPerDay + hours * MicrosPerHour + minutes * MicrosPerMinute +
            seconds * MicrosPerSecond + milliseconds * MicrosPerMillisecond + microseconds));

    public static TimeSpan FromDays(double value) => Interval(value, TimeSpan.TicksPerDay);
    public static TimeSpan FromHours(double value) => Interval(value, TimeSpan.TicksPerHour);
    public static TimeSpan FromMinutes(double value) => Interval(value, TimeSpan.TicksPerMinute);
    public static TimeSpan FromSeconds(double value) => Interval(value, TimeSpan.TicksPerSecond);
    public static TimeSpan FromMilliseconds(double value) => Interval(value, TimeSpan.TicksPerMillisecond);
    public static TimeSpan FromMicroseconds(double value) => Interval(value, TicksPerMicrosecond);
    public static TimeSpan FromDays(int days) => FromUnits(days, TimeSpan.TicksPerDay);
    public static TimeSpan FromHours(int hours) => FromUnits(hours, TimeSpan.TicksPerHour);
    public static TimeSpan FromMinutes(long minutes) => FromUnits(minutes, TimeSpan.TicksPerMinute);
    public static TimeSpan FromSeconds(long seconds) => FromUnits(seconds, TimeSpan.TicksPerSecond);
    public static TimeSpan FromMilliseconds(long milliseconds) => FromUnits(milliseconds, TimeSpan.TicksPerMillisecond);
    public static TimeSpan FromMicroseconds(long microseconds) => FromUnits(microseconds, TicksPerMicrosecond);

    // A scaled component may exceed Int64, then cancel another component.
    // Validate the exact aggregate, not the intermediate values.
    public static TimeSpan FromDays(int days, int hours = 0, long minutes = 0, long seconds = 0,
        long milliseconds = 0, long microseconds = 0) =>
        FromExactMicros((BigInteger)days * MicrosPerDay + (BigInteger)hours * MicrosPerHour +
            (BigInteger)minutes * MicrosPerMinute + (BigInteger)seconds * MicrosPerSecond +
            (BigInteger)milliseconds * MicrosPerMillisecond + microseconds);

    public static TimeSpan FromHours(int hours, long minutes = 0, long seconds = 0,
        long milliseconds = 0, long microseconds = 0) =>
        FromDays(0, hours, minutes, seconds, milliseconds, microseconds);

    public static TimeSpan FromMinutes(long minutes, long seconds = 0, long milliseconds = 0, long microseconds = 0) =>
        FromDays(0, 0, minutes, seconds, milliseconds, microseconds);

    public static TimeSpan FromSeconds(long seconds, long milliseconds = 0, long microseconds = 0) =>
        FromDays(0, 0, 0, seconds, milliseconds, microseconds);

    public static TimeSpan FromMilliseconds(long milliseconds, long microseconds) =>
        FromDays(0, 0, 0, 0, milliseconds, microseconds);

    public static int get_Microseconds_Instance(TimeSpan self) => (int)(self.Ticks / TicksPerMicrosecond % MicrosPerMillisecond);
    public static int get_Nanoseconds_Instance(TimeSpan self) => (int)(self.Ticks % TicksPerMicrosecond * 100);
    public static double get_TotalMicroseconds_Instance(TimeSpan self) => (double)self.Ticks / TicksPerMicrosecond;
    public static double get_TotalNanoseconds_Instance(TimeSpan self) => (double)self.Ticks * 100;
    public static double get_TotalDays_Instance(TimeSpan self) => (double)self.Ticks / TimeSpan.TicksPerDay;
    public static double get_TotalHours_Instance(TimeSpan self) => (double)self.Ticks / TimeSpan.TicksPerHour;
    public static double get_TotalMinutes_Instance(TimeSpan self) => (double)self.Ticks / TimeSpan.TicksPerMinute;
    public static double get_TotalSeconds_Instance(TimeSpan self) => (double)self.Ticks / TimeSpan.TicksPerSecond;
    public static double get_TotalMilliseconds_Instance(TimeSpan self)
    {
        const long scale = TimeSpan.TicksPerMillisecond;
        var value = (double)self.Ticks / scale;
        return Math.Max(long.MinValue / scale, Math.Min(long.MaxValue / scale, value));
    }

    public static TimeSpan Multiply_Instance(TimeSpan self, double factor) => op_Multiply(self, factor);
    public static TimeSpan Divide_Instance(TimeSpan self, double divisor) => op_Division(self, divisor);
    public static double Divide_Instance(TimeSpan self, TimeSpan ts) => op_Division(self, ts);
    public static TimeSpan op_Multiply(TimeSpan timeSpan, double factor) =>
        FromDoubleTicks(Math.Round(timeSpan.Ticks * RequireNumber(factor, nameof(factor))));
    public static TimeSpan op_Multiply(double factor, TimeSpan timeSpan) => op_Multiply(timeSpan, factor);
    public static TimeSpan op_Division(TimeSpan timeSpan, double divisor) =>
        FromDoubleTicks(Math.Round(timeSpan.Ticks / RequireNumber(divisor, nameof(divisor))));
    public static double op_Division(TimeSpan t1, TimeSpan t2) => t1.Ticks / (double)t2.Ticks;

    private const string RangeError = "TimeSpan overflowed because the duration is too long.";
    private const string NanError = "TimeSpan does not accept floating point Not-a-Number values.";
    private static double RequireNumber(double value, string? parameter = null) =>
        double.IsNaN(value) ? throw new ArgumentException(NanError, parameter) : value;

    private static TimeSpan FromUnits(long units, long scale)
    {
        if (units < long.MinValue / scale || units > long.MaxValue / scale)
            throw new ArgumentOutOfRangeException(null, RangeError);
        return new TimeSpan(units * scale);
    }

    private static TimeSpan FromExactMicros(BigInteger micros)
    {
        if (micros < long.MinValue / TicksPerMicrosecond || micros > long.MaxValue / TicksPerMicrosecond)
            throw new ArgumentOutOfRangeException(null, RangeError);
        return new TimeSpan((long)micros * TicksPerMicrosecond);
    }

    private static TimeSpan Interval(double value, double scale) => FromDoubleTicks(RequireNumber(value) * scale);
    private static TimeSpan FromDoubleTicks(double ticks)
    {
        // MaxValue converts to 2^63 as double. .NET maps that exact input back to MaxValue.
        if (ticks > (double)long.MaxValue || ticks < (double)long.MinValue || double.IsNaN(ticks))
            throw new OverflowException(RangeError);
        return ticks == (double)long.MaxValue ? TimeSpan.MaxValue : new TimeSpan((long)ticks);
    }
}

internal static class GuidBits
{
    public static int get_Version_Instance(Guid self) => self.ToByteArray()[7] >> 4;
    public static int get_Variant_Instance(Guid self) => self.ToByteArray()[8] >> 4;
    public static byte[] ToByteArray_Instance(Guid self, bool bigEndian)
    {
        byte[] bytes = self.ToByteArray();
        if (bigEndian)
        {
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
        }
        return bytes;
    }
}
#endif
