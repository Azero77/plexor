namespace AlphaZero.Modules.Payments.Domain.Reconciliation;

public enum ReconciliationRunKind
{
    LedgerInternal,
    LedgerVsProvider,
    ProviderHealth,
    MirrorVsCourses,
    StaleSessions,
    UnappliedReceipts,
    NegativePayables,
    PiiErasure
}

public enum ReconciliationRunStatus
{
    Running,
    Completed,
    Failed
}

public enum ReconciliationFindingSeverity
{
    Info,
    Warning,
    Critical
}

public enum ProviderUpstreamSignal
{
    Unknown,
    AuthenticationFailed,
    SessionExpired,
    SubscriptionUnavailable,
    PaidSubscriptionRequired,
    ReceiverAddressUnavailable,
    RateLimited,
    TransientUnavailable,
    Timeout,
    CircuitOpen,
    ContractRejected,
    InvalidResponse,
    NotFound
}

public sealed record HealthEvaluationFinding(
    ReconciliationFindingSeverity Severity,
    string Kind,
    string Detail);

public static class ShamCashHealthEvaluator
{
    public static HealthEvaluationFinding? EvaluateUpstreamError(ProviderUpstreamSignal signal, string? detail)
    {
        var message = string.IsNullOrWhiteSpace(detail) ? signal.ToString() : detail;

        return signal switch
        {
            ProviderUpstreamSignal.AuthenticationFailed =>
                new HealthEvaluationFinding(ReconciliationFindingSeverity.Critical, "AuthInvalid", message),
            ProviderUpstreamSignal.SessionExpired =>
                new HealthEvaluationFinding(ReconciliationFindingSeverity.Critical, "ShamCashSessionExpired", message),
            ProviderUpstreamSignal.SubscriptionUnavailable =>
                new HealthEvaluationFinding(ReconciliationFindingSeverity.Critical, "SubscriptionUnavailable", message),
            ProviderUpstreamSignal.PaidSubscriptionRequired =>
                new HealthEvaluationFinding(ReconciliationFindingSeverity.Critical, "PaidSubscriptionRequired", message),
            ProviderUpstreamSignal.ReceiverAddressUnavailable =>
                new HealthEvaluationFinding(ReconciliationFindingSeverity.Critical, "ReceiverAddressUnavailable", message),
            ProviderUpstreamSignal.Unknown
                or ProviderUpstreamSignal.RateLimited
                or ProviderUpstreamSignal.TransientUnavailable
                or ProviderUpstreamSignal.Timeout
                or ProviderUpstreamSignal.CircuitOpen
                or ProviderUpstreamSignal.ContractRejected
                or ProviderUpstreamSignal.InvalidResponse
                or ProviderUpstreamSignal.NotFound => null,
            _ => throw new ArgumentOutOfRangeException(nameof(signal), signal, "Unhandled upstream signal.")
        };
    }

    public static IReadOnlyList<HealthEvaluationFinding> EvaluateAccountSnapshot(
        string? status,
        string? providerSessionStatus,
        string? subscriptionType,
        DateTime? subscriptionExpiresAtUtc,
        string? address,
        DateTime utcNow)
    {
        var findings = new List<HealthEvaluationFinding>();

        if (!string.Equals(status, "active", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new HealthEvaluationFinding(
                ReconciliationFindingSeverity.Critical,
                "ProviderAccountInactive",
                $"ShamCash account status is '{status ?? "unknown"}' (expected 'active')."));
        }

        if (!string.Equals(providerSessionStatus, "valid", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(providerSessionStatus, "active", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new HealthEvaluationFinding(
                ReconciliationFindingSeverity.Critical,
                "ShamCashSessionExpired",
                $"ShamCash provider_session_status is '{providerSessionStatus ?? "unknown"}'."));
        }

        if (!string.Equals(subscriptionType, "paid", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new HealthEvaluationFinding(
                ReconciliationFindingSeverity.Critical,
                "PaidSubscriptionRequired",
                $"ShamCash subscription_type is '{subscriptionType ?? "none"}' (expected 'paid')."));
        }

        if (subscriptionExpiresAtUtc is { } expiresAt && expiresAt <= utcNow)
        {
            findings.Add(new HealthEvaluationFinding(
                ReconciliationFindingSeverity.Critical,
                "SubscriptionUnavailable",
                $"ShamCash subscription expired at {expiresAt:O}."));
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            findings.Add(new HealthEvaluationFinding(
                ReconciliationFindingSeverity.Critical,
                "ReceiverAddressUnavailable",
                "ShamCash account receiver address is unavailable."));
        }

        return findings;
    }

    public static HealthEvaluationFinding? EvaluateBalanceDrift(
        string currency,
        decimal ledgerBalance,
        decimal providerAvailable,
        decimal providerBlocked)
    {
        var providerTotal = providerAvailable + providerBlocked;
        if (ledgerBalance == providerTotal)
            return null;

        var delta = providerTotal - ledgerBalance;
        return new HealthEvaluationFinding(
            ReconciliationFindingSeverity.Critical,
            "BalanceDrift",
            $"Zero-tolerance ShamCash balance drift for {currency}: Ledger ProviderAsset={ledgerBalance}, Provider(available+blocked)={providerTotal} (available={providerAvailable}, blocked={providerBlocked}, delta={delta}).");
    }

    public static DateTime ComputeTransactionsStartAtUtc(
        DateTime? lastSyncedUntilUtc,
        DateTime? maxOccurredAtUtc,
        DateTime utcNow,
        TimeSpan overlapWindow,
        TimeSpan initialLookback)
    {
        var effectiveOverlap = overlapWindow > TimeSpan.Zero ? overlapWindow : TimeSpan.Zero;
        var anchor = lastSyncedUntilUtc ?? maxOccurredAtUtc ?? utcNow.Subtract(initialLookback);
        return PaymentTimestamps.NormalizeUtc(anchor).Subtract(effectiveOverlap);
    }
}
