namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashOptions
{
    public const string SectionName = "Payments:ShamCash";
    public const string DefaultBaseUrl = "https://api.shamcash-api.com/v1/";

    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string? NoteHmacSecretName { get; set; }
    public Dictionary<string, string> AccountNoteHmacSecretNames { get; set; } = new(StringComparer.Ordinal);
    public int ReadBudgetPerMinute { get; set; } = 6;
    public int ReadWindowSeconds { get; set; } = 60;
    public TimeSpan GetAttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan CreateInvoiceAttemptTimeout { get; set; } = TimeSpan.FromSeconds(6);
    public TimeSpan GetRetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan CreateInvoiceRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public int CircuitBreakerMinimumThroughput { get; set; } = 5;
    public double CircuitBreakerFailureRatio { get; set; } = 0.5;
    public int CircuitBreakerSamplingDurationSeconds { get; set; } = 30;
    public int CircuitBreakerBreakDurationSeconds { get; set; } = 15;
    public bool EnableBackgroundSync { get; set; } = true;
    public TimeSpan WorkerTickInterval { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan TransactionsSyncInterval { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan StaleInvoiceCheckInterval { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan HealthProbeInterval { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan DailyReconciliationInterval { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan TransactionsOverlapWindow { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan InitialTransactionsLookback { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan StalePendingInvoiceAge { get; set; } = TimeSpan.FromMinutes(30);
    public int TransactionsPageLimit { get; set; } = 100;
    public int StaleInvoiceBatchLimit { get; set; } = 10;

    public Uri GetNormalizedBaseUri()
    {
        var raw = string.IsNullOrWhiteSpace(BaseUrl) ? DefaultBaseUrl : BaseUrl.Trim();
        if (!raw.EndsWith('/'))
            raw += "/";
        return new Uri(raw, UriKind.Absolute);
    }

    public string? ResolveNoteHmacSecretName(Guid providerAccountId, string externalAccountId)
    {
        if (providerAccountId != Guid.Empty
            && AccountNoteHmacSecretNames.TryGetValue(providerAccountId.ToString("D"), out var byId)
            && !string.IsNullOrWhiteSpace(byId))
        {
            return byId;
        }

        if (!string.IsNullOrWhiteSpace(externalAccountId)
            && AccountNoteHmacSecretNames.TryGetValue(externalAccountId, out var byExternal)
            && !string.IsNullOrWhiteSpace(byExternal))
        {
            return byExternal;
        }

        return string.IsNullOrWhiteSpace(NoteHmacSecretName) ? null : NoteHmacSecretName;
    }
}
