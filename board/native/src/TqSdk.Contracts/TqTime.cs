namespace TqSdk.Contracts;

public static class TqTime
{
    /// <summary>Normalizes ns/us/ms/s timestamps to Unix milliseconds.</summary>
    public static long ToMilliseconds(long value)
    {
        if (value >= 100_000_000_000_000_000) return value / 1_000_000;
        if (value >= 100_000_000_000_000) return value / 1_000;
        if (value >= 100_000_000_000) return value;
        return value * 1_000;
    }

    public static long ToNanoseconds(long milliseconds) => milliseconds * 1_000_000;
}
