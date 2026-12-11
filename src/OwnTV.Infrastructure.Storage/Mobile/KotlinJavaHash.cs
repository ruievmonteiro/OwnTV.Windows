namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Ports Java/Kotlin <c>Objects.hash</c> boxing semantics so Mobile-populated <c>contentHash</c>
/// values remain stable when the Windows writer produces them. No cryptographic hash is used.
/// </summary>
public static class KotlinJavaHash
{
    /// <summary><c>java.util.Objects.hash(values…)</c>: seed 1, each slot multiplied by 31.</summary>
    public static int Hash(params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var result = 1;
        foreach (var value in values)
        {
            result = unchecked(31 * result + ObjectHashCode(value));
        }

        return result;
    }

    public static int StringHashCode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var hash = 0;
        foreach (var ch in value)
        {
            hash = unchecked(31 * hash + ch);
        }

        return hash;
    }

    public static int LongHashCode(long value) =>
        unchecked((int)(value ^ (long)((ulong)value >> 32)));

    public static int DoubleHashCode(double value)
    {
        var bits = double.IsNaN(value)
            ? 0x7ff8000000000000L // canonicalize like Double.doubleToLongBits(Double.NaN).
            : BitConverter.DoubleToInt64Bits(value); // +0.0 → 0; -0.0 → INT64_MIN.
        return LongHashCode(bits);
    }

    private static int ObjectHashCode(object? value) => value switch
    {
        null => 0,
        string text => StringHashCode(text),
        int number => number,
        long number => LongHashCode(number),
        short number => number,
        sbyte number => number,
        byte number => number,
        bool flag => flag ? 1231 : 1237,
        double number => DoubleHashCode(number),
        float number => FloatHashCode(number),
        char character => character,
        _ => throw new ArgumentException($"Unsupported Java-hash value type '{value.GetType().FullName}'.", nameof(value)),
    };

    private static int FloatHashCode(float value)
    {
        if (float.IsNaN(value))
        {
            return 0x7fc00000;
        }

        return BitConverter.SingleToInt32Bits(value); // Java Float.hashCode(+0.0f)=0; -0.0f=INT32_MIN.
    }
}
