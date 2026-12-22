using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Settlements;

public sealed record SettlementRiskParameters(
    short ShortHoldDays,
    decimal ReserveRate,
    short DisputeHoldDays);

public sealed record SettlementRiskOverride(
    short? ShortHoldDays,
    decimal? ReserveRate,
    short? DisputeHoldDays);

public sealed record SettlementCaptureSnapshot(
    Guid PurchaseId,
    DateTime PaidAtUtc,
    decimal SettlementAmount,
    decimal CommissionShare,
    decimal SucceededRefunds,
    decimal PendingRefunds,
    decimal WithdrawnUnreinstatedDisputeExposure,
    bool HasOpenRefundRequest);

public sealed record SettlementPolicyInput(
    string Currency,
    DateTime UtcNow,
    decimal LedgerBalance,
    decimal PendingRefundsPayable,
    bool RequiresDailyReconciliation,
    ProviderAccountStatus ProviderAccountStatus,
    bool HasUnresolvedCriticalBalanceDrift,
    DateTime? LastDailyReconciliationSyncedUntilUtc,
    TimeSpan DailyReconciliationStalenessThreshold,
    SettlementRiskParameters RouteRisk,
    SettlementRiskOverride? OverrideRisk,
    IReadOnlyList<SettlementCaptureSnapshot> Captures);

public sealed record SettlementPositionResult(
    string Currency,
    decimal LedgerBalance,
    decimal PendingRefundsPayable,
    decimal OpenRefundRequestsPayable,
    decimal ShortHoldAmount,
    decimal RollingReserveAmount,
    decimal UncoveredCaptureHoldAmount,
    decimal SettleableBalance,
    bool IsAccountBlocked,
    string? AccountBlockReason,
    short EffectiveShortHoldDays,
    decimal EffectiveReserveRate,
    short EffectiveDisputeHoldDays,
    DateTime? LastDailyReconciliationSyncedUntilUtc);

public static class SettlementPolicy
{
    public const int DefaultDailyReconciliationStalenessHours = 48;

    public static decimal ComputeAcademyPayableLeg(decimal grossAmount, decimal commissionShare, string currency)
    {
        if (grossAmount <= 0m)
            return 0m;

        var commission = Money.Round(grossAmount * commissionShare, currency);
        return grossAmount - commission;
    }

    public static ErrorOr<SettlementRiskParameters> ResolveEffectiveRisk(
        SettlementRiskParameters routeRisk,
        SettlementRiskOverride? overrideRisk)
    {
        if (routeRisk.ShortHoldDays < 0 || routeRisk.DisputeHoldDays < 0 || routeRisk.ReserveRate is < 0m or > 1m)
        {
            return Error.Validation(
                "SettlementPolicy.InvalidRouteRisk",
                "Route hold days must be non-negative and ReserveRate must be within [0, 1].");
        }

        var effectiveShortHoldDays = Math.Max(routeRisk.ShortHoldDays, overrideRisk?.ShortHoldDays ?? routeRisk.ShortHoldDays);
        var effectiveReserveRate = Math.Max(routeRisk.ReserveRate, overrideRisk?.ReserveRate ?? routeRisk.ReserveRate);
        var effectiveDisputeHoldDays = Math.Max(routeRisk.DisputeHoldDays, overrideRisk?.DisputeHoldDays ?? routeRisk.DisputeHoldDays);

        if (effectiveReserveRate is < 0m or > 1m)
        {
            return Error.Validation(
                "SettlementPolicy.InvalidReserveRate",
                "Effective ReserveRate must be within [0, 1].");
        }

        if (effectiveDisputeHoldDays < effectiveShortHoldDays)
        {
            return Error.Validation(
                "SettlementPolicy.InvalidHoldOrder",
                "Effective DisputeHoldDays must be greater than or equal to effective ShortHoldDays.");
        }

        return new SettlementRiskParameters(effectiveShortHoldDays, effectiveReserveRate, effectiveDisputeHoldDays);
    }

    public static ErrorOr<SettlementPositionResult> Evaluate(SettlementPolicyInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Currency))
            return Error.Validation("SettlementPolicy.Currency", "Currency is required.");

        var currency = input.Currency.Trim().ToUpperInvariant();
        if (!Money.TryGetExponent(currency, out _))
            return Error.Validation("SettlementPolicy.UnsupportedCurrency", $"Unsupported currency '{currency}'.");

        if (input.DailyReconciliationStalenessThreshold <= TimeSpan.Zero)
        {
            return Error.Validation(
                "SettlementPolicy.InvalidStalenessThreshold",
                "DailyReconciliationStalenessThreshold must be positive.");
        }

        var effectiveRiskResult = ResolveEffectiveRisk(input.RouteRisk, input.OverrideRisk);
        if (effectiveRiskResult.IsError)
            return effectiveRiskResult.Errors;

        var risk = effectiveRiskResult.Value;
        var utcNow = PaymentTimestamps.NormalizeUtc(input.UtcNow);
        var lastSyncedUntil = input.LastDailyReconciliationSyncedUntilUtc is { } s
            ? PaymentTimestamps.NormalizeUtc(s)
            : (DateTime?)null;

        var blockReason = EvaluateAccountBlockReason(input, utcNow, lastSyncedUntil);

        var openRefundRequestsPayable = 0m;
        var shortHoldAmount = 0m;
        var rollingReserveAmount = 0m;
        var uncoveredCaptureHoldAmount = 0m;

        var shortHoldSpan = TimeSpan.FromDays(risk.ShortHoldDays);
        var disputeHoldSpan = TimeSpan.FromDays(risk.DisputeHoldDays);

        foreach (var capture in input.Captures)
        {
            if (capture.CommissionShare is < 0m or > 1m)
            {
                return Error.Validation(
                    "SettlementPolicy.InvalidCommissionShare",
                    $"Purchase {capture.PurchaseId:D} has CommissionShare outside [0, 1].");
            }

            var settledOrWithdrawn = Math.Max(0m, capture.SucceededRefunds)
                                   + Math.Max(0m, capture.WithdrawnUnreinstatedDisputeExposure);
            var remainingRefundableGross = Math.Max(0m, capture.SettlementAmount - settledOrWithdrawn);
            if (remainingRefundableGross <= 0m)
                continue;

            var pendingRefundGross = Math.Min(remainingRefundableGross, Math.Max(0m, capture.PendingRefunds));
            var netHoldableGross = remainingRefundableGross - pendingRefundGross;
            if (netHoldableGross <= 0m)
                continue;

            var netHoldablePayable = ComputeAcademyPayableLeg(netHoldableGross, capture.CommissionShare, currency);
            if (netHoldablePayable <= 0m)
                continue;

            if (capture.HasOpenRefundRequest)
            {
                openRefundRequestsPayable += netHoldablePayable;
                continue;
            }

            var paidAtUtc = PaymentTimestamps.NormalizeUtc(capture.PaidAtUtc);
            var age = utcNow - paidAtUtc;
            var isUncoveredByDailySync = input.RequiresDailyReconciliation
                                         && lastSyncedUntil is { } syncTs
                                         && paidAtUtc > syncTs;

            // Non-overlapping hold priority: uncovered capture (100%) -> short hold (100%) -> rolling reserve -> released (0%).
            if (isUncoveredByDailySync)
            {
                uncoveredCaptureHoldAmount += netHoldablePayable;
            }
            else if (age < shortHoldSpan)
            {
                shortHoldAmount += netHoldablePayable;
            }
            else if (age < disputeHoldSpan)
            {
                rollingReserveAmount += Money.Round(netHoldablePayable * risk.ReserveRate, currency);
            }
        }

        var normalizedPendingRefunds = Math.Max(0m, input.PendingRefundsPayable);
        var settleableBalance = blockReason is not null
            ? 0m
            : Math.Max(
                0m,
                input.LedgerBalance
                - normalizedPendingRefunds
                - openRefundRequestsPayable
                - shortHoldAmount
                - rollingReserveAmount
                - uncoveredCaptureHoldAmount);

        return new SettlementPositionResult(
            currency,
            Money.Round(input.LedgerBalance, currency),
            Money.Round(normalizedPendingRefunds, currency),
            Money.Round(openRefundRequestsPayable, currency),
            Money.Round(shortHoldAmount, currency),
            Money.Round(rollingReserveAmount, currency),
            Money.Round(uncoveredCaptureHoldAmount, currency),
            Money.Round(settleableBalance, currency),
            blockReason is not null,
            blockReason,
            risk.ShortHoldDays,
            risk.ReserveRate,
            risk.DisputeHoldDays,
            lastSyncedUntil);
    }

    private static string? EvaluateAccountBlockReason(
        SettlementPolicyInput input,
        DateTime utcNow,
        DateTime? lastSyncedUntil)
    {
        if (!input.RequiresDailyReconciliation)
            return null;

        if (input.ProviderAccountStatus == ProviderAccountStatus.Degraded)
            return "ProviderAccountDegraded";

        if (input.ProviderAccountStatus == ProviderAccountStatus.Disabled)
            return "ProviderAccountDisabled";

        if (input.HasUnresolvedCriticalBalanceDrift)
            return "CriticalBalanceDrift";

        if (lastSyncedUntil is null)
            return "DailyReconciliationMissing";

        if (utcNow - lastSyncedUntil.Value > input.DailyReconciliationStalenessThreshold)
            return "DailyReconciliationStale";

        return null;
    }
}
