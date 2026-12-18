namespace AlphaZero.Modules.Payments.Domain;

/// <summary>
/// Normalizes timestamps to UTC truncated to PostgreSQL microsecond precision so
/// ProviderTransactions.OccurredAt and LedgerEntries.EffectiveAt never drift by 1µs.
/// </summary>
public static class PaymentTimestamps
{
    public static DateTime NormalizeUtc(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);
    }

    public static DateTime NormalizeUtc(DateTimeOffset value) =>
        NormalizeUtc(value.UtcDateTime);
}
