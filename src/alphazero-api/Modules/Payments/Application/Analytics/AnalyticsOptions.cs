namespace AlphaZero.Modules.Payments.Application.Analytics;

/// <summary>
/// Configuration for ProductDailyPurchases sliding UTC-day projection refresh.
/// Dark-safe by default (RefreshWorkerEnabled = false).
/// </summary>
public sealed class AnalyticsOptions
{
    public const string SectionName = "Payments:Analytics";

    public bool RefreshWorkerEnabled { get; set; }

    public int SlidingWindowDays { get; set; } = 3;

    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(15);

    public int GetEffectiveSlidingWindowDays() => SlidingWindowDays > 0 ? SlidingWindowDays : 3;

    public TimeSpan GetEffectiveRefreshInterval() =>
        RefreshInterval > TimeSpan.Zero ? RefreshInterval : TimeSpan.FromMinutes(15);
}
