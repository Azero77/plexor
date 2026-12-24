using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace AlphaZero.Modules.Payments.Application.Observability;

/// <summary>
/// Consolidated OpenTelemetry Meter and instruments for the Payments module.
/// Meter name <see cref="MeterName"/> is shared with <see cref="Webhooks.WebhookArchiveTelemetry"/>.
/// </summary>
public static class PaymentsTelemetry
{
    public const string MeterName = "AlphaZero.Payments";

    public static readonly Meter Meter = new(MeterName);

    private static readonly ConcurrentDictionary<string, DateTime> LastReconciliationRunUtc = new();
    private static readonly ConcurrentDictionary<string, double> ReconciliationStalenessFlags = new();

    public static readonly Histogram<double> WebhookIngestDurationMs = Meter.CreateHistogram<double>(
        "payments.webhooks.ingest.duration",
        unit: "ms",
        description: "Duration of verified webhook ingest including event, payload, and outbox commit.");

    public static readonly Counter<long> StuckWebhooksRedriven = Meter.CreateCounter<long>(
        "payments.webhooks.stuck_redriven",
        description: "Count of stale/stuck webhook events re-driven by the sweeper.");

    public static readonly Counter<long> WebhookSweeperFailures = Meter.CreateCounter<long>(
        "payments.webhooks.sweeper_failures",
        description: "Count of failed webhook sweeper passes.");

    public static readonly Counter<long> ArchiveUploadFailures = Meter.CreateCounter<long>(
        "payments.webhook_archive.upload_failures",
        description: "Count of webhook archive upload or read-back verification failures.");

    public static readonly Counter<long> ArchiveMissingActive = Meter.CreateCounter<long>(
        "payments.webhook_archive.missing_active",
        description: "Count of S3 NoSuchKey occurrences inside the active 90-day retention window.");

    public static readonly Counter<long> ArchivedPayloads = Meter.CreateCounter<long>(
        "payments.webhook_archive.archived",
        description: "Count of webhook payloads successfully scrubbed, archived, and verified.");

    public static readonly Histogram<double> ReconciliationRunDurationMs = Meter.CreateHistogram<double>(
        "payments.reconciliation.run.duration",
        unit: "ms",
        description: "Duration of reconciliation runs per kind and provider.");

    public static readonly Counter<long> ReconciliationRunFailures = Meter.CreateCounter<long>(
        "payments.reconciliation.run.failures",
        description: "Count of failed reconciliation runs per kind and provider.");

    public static readonly Counter<long> CriticalFindings = Meter.CreateCounter<long>(
        "payments.reconciliation.critical_findings",
        description: "Count of Critical reconciliation findings (BalanceDrift, UnappliedCaptureDispute, StaleSettlement, NegativePayable).");

    public static readonly ObservableGauge<double> ReconciliationRunAgeSeconds = Meter.CreateObservableGauge(
        "payments.reconciliation.run.age_seconds",
        ObserveReconciliationAges,
        unit: "s",
        description: "Seconds elapsed since the last completed reconciliation run per kind and provider.");

    public static readonly ObservableGauge<double> ReconciliationStale = Meter.CreateObservableGauge(
        "payments.reconciliation.run.stale",
        ObserveReconciliationStaleness,
        description: "1 if the reconciliation run is past its expected interval/SLA, 0 otherwise.");

    public static readonly Counter<long> LedgerLockWaits = Meter.CreateCounter<long>(
        "payments.ledger.lock_waits",
        description: "Count of PostgreSQL lock-wait / serialization / deadlock errors on ledger writes.");

    public static readonly Counter<long> LedgerTriggerFailures = Meter.CreateCounter<long>(
        "payments.ledger.trigger_failures",
        description: "Count of PostgreSQL trigger / check constraint failures on ledger writes.");

    public static readonly Histogram<double> AnalyticsRebuildDurationMs = Meter.CreateHistogram<double>(
        "payments.analytics.rebuild.duration",
        unit: "ms",
        description: "Duration of ProductDailyPurchases rebuild passes.");

    public static readonly Counter<long> AnalyticsRebuildFailures = Meter.CreateCounter<long>(
        "payments.analytics.rebuild.failures",
        description: "Count of failed ProductDailyPurchases rebuild passes.");

    public static void RecordReconciliationRun(
        string kind,
        string provider,
        double durationMs,
        bool succeeded,
        DateTime completedAtUtc,
        TimeSpan expectedInterval)
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new("kind", kind),
            new("provider", provider)
        };

        ReconciliationRunDurationMs.Record(durationMs, tags);
        if (!succeeded)
        {
            ReconciliationRunFailures.Add(1, tags);
            ReconciliationStalenessFlags[BuildReconciliationKey(kind, provider)] = 1d;
            return;
        }

        var key = BuildReconciliationKey(kind, provider);
        LastReconciliationRunUtc[key] = completedAtUtc;
        var isStale = expectedInterval > TimeSpan.Zero
            && DateTime.UtcNow - completedAtUtc > expectedInterval;
        ReconciliationStalenessFlags[key] = isStale ? 1d : 0d;
    }

    public static void RecordCriticalFinding(string kind, string? provider = null)
    {
        CriticalFindings.Add(1,
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("provider", provider ?? "internal"));
    }

    public static void UpdateReconciliationAge(string kind, string provider, DateTime lastCompletedAtUtc, bool isStale)
    {
        var key = BuildReconciliationKey(kind, provider);
        LastReconciliationRunUtc[key] = lastCompletedAtUtc;
        ReconciliationStalenessFlags[key] = isStale ? 1d : 0d;
    }

    private static string BuildReconciliationKey(string kind, string provider) => $"{kind}|{provider}";

    private static IEnumerable<Measurement<double>> ObserveReconciliationAges()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, completedAt) in LastReconciliationRunUtc)
        {
            var sep = key.IndexOf('|');
            var kind = sep >= 0 ? key[..sep] : key;
            var provider = sep >= 0 ? key[(sep + 1)..] : "internal";
            var ageSeconds = Math.Max(0d, (now - completedAt).TotalSeconds);
            yield return new Measurement<double>(
                ageSeconds,
                new KeyValuePair<string, object?>("kind", kind),
                new KeyValuePair<string, object?>("provider", provider));
        }
    }

    private static IEnumerable<Measurement<double>> ObserveReconciliationStaleness()
    {
        foreach (var (key, stale) in ReconciliationStalenessFlags)
        {
            var sep = key.IndexOf('|');
            var kind = sep >= 0 ? key[..sep] : key;
            var provider = sep >= 0 ? key[(sep + 1)..] : "internal";
            yield return new Measurement<double>(
                stale,
                new KeyValuePair<string, object?>("kind", kind),
                new KeyValuePair<string, object?>("provider", provider));
        }
    }
}
