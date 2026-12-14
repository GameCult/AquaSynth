#if NETSTANDARD2_1
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("AquaSynth.Faust")]

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute : Attribute
    {
        public CompilerFeatureRequiredAttribute(string featureName)
        {
            FeatureName = featureName;
        }

        public string FeatureName { get; }

        public bool IsOptional { get; init; }

        public const string RefStructs = nameof(RefStructs);
        public const string RequiredMembers = nameof(RequiredMembers);
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    [AttributeUsage(AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute
    {
    }
}
#else
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("AquaSynth.Faust")]
#endif

namespace AquaSynth.Dsl
{
#if NETSTANDARD2_1
internal static class NetStandard21LinqExtensions
{
    public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source) =>
        source.OrderBy(static item => item);

    public static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source, IComparer<T>? comparer) =>
        source.OrderBy(static item => item, comparer);

    public static TSource? MinBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> keySelector)
    {
        var comparer = Comparer<TKey>.Default;
        using var e = source.GetEnumerator();
        if (!e.MoveNext())
        {
            if (default(TSource) is null)
            {
                return default;
            }

            throw new InvalidOperationException("Sequence contains no elements.");
        }

        var value = e.Current;
        var key = keySelector(value);
        while (e.MoveNext())
        {
            var nextValue = e.Current;
            var nextKey = keySelector(nextValue);
            if (comparer.Compare(nextKey, key) < 0)
            {
                key = nextKey;
                value = nextValue;
            }
        }

        return value;
    }
}
#endif

internal static class NetStandard21Compat
{
    public const float MathFTau = 6.283185307179586476925286766559f;
    public const double MathTau = 6.283185307179586476925286766559d;

    public static bool IsFinite(float value) =>
#if NETSTANDARD2_1
        !float.IsNaN(value) && !float.IsInfinity(value);
#else
        float.IsFinite(value);
#endif

    public static bool IsFinite(double value) =>
#if NETSTANDARD2_1
        !double.IsNaN(value) && !double.IsInfinity(value);
#else
        double.IsFinite(value);
#endif

    public static float Log2(float value) =>
#if NETSTANDARD2_1
        MathF.Log(value) / MathF.Log(2f);
#else
        MathF.Log2(value);
#endif

    public static double Log2(double value) =>
#if NETSTANDARD2_1
        Math.Log(value) / Math.Log(2d);
#else
        Math.Log2(value);
#endif

    public static uint SingleToUInt32Bits(float value) =>
#if NETSTANDARD2_1
        unchecked((uint)BitConverter.SingleToInt32Bits(value));
#else
        BitConverter.SingleToUInt32Bits(value);
#endif

    public static TimeSpan GetElapsedTime(long startingTimestamp) =>
#if NETSTANDARD2_1
        TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - startingTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency);
#else
        System.Diagnostics.Stopwatch.GetElapsedTime(startingTimestamp);
#endif

    public static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    public static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    public static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || IsAsciiDigit(c);

    public static bool IsAsciiLetterLower(char c) => c >= 'a' && c <= 'z';

    public static bool IsAsciiLetterUpper(char c) => c >= 'A' && c <= 'Z';

    public static bool IsAsciiHexDigit(char c) =>
        IsAsciiDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    public static void ThrowIfNull(object? argument, string? paramName = null)
    {
#if NETSTANDARD2_1
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }
#else
        ArgumentNullException.ThrowIfNull(argument, paramName);
#endif
    }

    public static void ThrowIfNullOrWhiteSpace(string? argument, string? paramName = null)
    {
#if NETSTANDARD2_1
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (string.IsNullOrWhiteSpace(argument))
        {
            throw new ArgumentException("The value cannot be an empty string or composed entirely of whitespace.", paramName);
        }
#else
        ArgumentException.ThrowIfNullOrWhiteSpace(argument, paramName);
#endif
    }

    public static void ThrowIfNullOrEmpty(string? argument, string? paramName = null)
    {
#if NETSTANDARD2_1
        if (argument is null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (argument.Length == 0)
        {
            throw new ArgumentException("The value cannot be an empty string.", paramName);
        }
#else
        ArgumentException.ThrowIfNullOrEmpty(argument, paramName);
#endif
    }

    public static void ThrowIfDisposed(bool condition, object instance)
    {
#if NETSTANDARD2_1
        if (condition)
        {
            throw new ObjectDisposedException(instance?.GetType().FullName);
        }
#else
        ObjectDisposedException.ThrowIf(condition, instance);
#endif
    }

    public static string Sha256Hex(byte[] data, bool lowerCase = false)
    {
#if NETSTANDARD2_1
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data);
        var hex = BitConverter.ToString(hash).Replace("-", string.Empty);
        return lowerCase ? hex.ToLowerInvariant() : hex;
#else
        var hash = SHA256.HashData(data);
        var hex = Convert.ToHexString(hash);
        return lowerCase ? hex.ToLowerInvariant() : hex;
#endif
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data, bool lowerCase = false) =>
#if NETSTANDARD2_1
        Sha256Hex(data.ToArray(), lowerCase);
#else
        lowerCase ? Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() : Convert.ToHexString(SHA256.HashData(data));
#endif

    public static string Sha256Hex(string utf8Text, bool lowerCase = false) =>
        Sha256Hex(Encoding.UTF8.GetBytes(utf8Text), lowerCase);

    public static string Sha256Hex(Stream stream, bool lowerCase = false)
    {
#if NETSTANDARD2_1
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        var hex = BitConverter.ToString(hash).Replace("-", string.Empty);
        return lowerCase ? hex.ToLowerInvariant() : hex;
#else
        var hash = SHA256.HashData(stream);
        var hex = Convert.ToHexString(hash);
        return lowerCase ? hex.ToLowerInvariant() : hex;
#endif
    }

    public static string[] SplitTrimmed(string value, params char[] separators)
    {
#if NETSTANDARD2_1
        var raw = value.Split(separators, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<string>(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var trimmed = raw[i].Trim();
            if (trimmed.Length > 0)
            {
                list.Add(trimmed);
            }
        }

        return list.ToArray();
#else
        return value.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
#endif
    }

    public static string[] SplitTrimmedKeepEmpty(string value, char separator)
    {
#if NETSTANDARD2_1
        var raw = value.Split(separator);
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = raw[i].Trim();
        }

        return raw;
#else
        return value.Split(separator, StringSplitOptions.TrimEntries);
#endif
    }

    public static string[] SplitTrimmed(string value, char separator, int count)
    {
#if NETSTANDARD2_1
        var raw = value.Split(new[] { separator }, count, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<string>(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var trimmed = raw[i].Trim();
            if (trimmed.Length > 0)
            {
                list.Add(trimmed);
            }
        }

        return list.ToArray();
#else
        return value.Split(separator, count, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
#endif
    }
}
}
