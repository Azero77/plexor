using AlphaZero.Modules.Payments.Domain.Ledger;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Purchases;

public sealed record RefundabilityDecision(
    Money RemainingRefundable,
    Money RequestedAmount,
    Money RemainingAfterReservation);

/// <summary>
/// Canonical Q41 refundability policy:
/// RemainingRefundable = SettlementGross - PendingAndSucceededRefunds - WithdrawnUnreinstatedDisputeExposure.
/// </summary>
public static class RefundabilityPolicy
{
    public static ErrorOr<decimal> ComputeRawRemainingAmount(
        Money settlementGross,
        Money pendingAndSucceededRefunds,
        Money withdrawnUnreinstatedDisputeExposure)
    {
        if (settlementGross.Amount <= 0)
            return Error.Validation("Refundability.Gross", "Settlement gross must be positive.");

        if (pendingAndSucceededRefunds.Currency != settlementGross.Currency
            || withdrawnUnreinstatedDisputeExposure.Currency != settlementGross.Currency)
            return Error.Validation("Refundability.CurrencyMismatch",
                "Refundability inputs must use the Purchase settlement currency.");

        if (pendingAndSucceededRefunds.Amount < 0 || withdrawnUnreinstatedDisputeExposure.Amount < 0)
            return Error.Validation("Refundability.NegativeExposure",
                "Refund and dispute exposure totals cannot be negative.");

        return settlementGross.Amount
            - pendingAndSucceededRefunds.Amount
            - withdrawnUnreinstatedDisputeExposure.Amount;
    }

    public static ErrorOr<Money> ComputeRemainingRefundable(
        Money settlementGross,
        Money pendingAndSucceededRefunds,
        Money withdrawnUnreinstatedDisputeExposure)
    {
        var rawRemaining = ComputeRawRemainingAmount(
            settlementGross,
            pendingAndSucceededRefunds,
            withdrawnUnreinstatedDisputeExposure);
        if (rawRemaining.IsError) return rawRemaining.Errors;

        var clampedRemaining = rawRemaining.Value <= 0m ? 0m : rawRemaining.Value;
        return Money.Create(clampedRemaining, settlementGross.Currency, allowZero: true);
    }

    public static ErrorOr<RefundabilityDecision> Evaluate(
        Money settlementGross,
        Money pendingAndSucceededRefunds,
        Money withdrawnUnreinstatedDisputeExposure,
        Money requestedAmount)
    {
        if (requestedAmount.Amount <= 0)
            return Error.Validation("Refundability.RequestedAmount", "Requested refund amount must be positive.");

        if (requestedAmount.Currency != settlementGross.Currency)
            return Error.Validation("Refundability.CurrencyMismatch",
                "Requested refund currency must match the Purchase settlement currency.");

        var remainingResult = ComputeRemainingRefundable(
            settlementGross,
            pendingAndSucceededRefunds,
            withdrawnUnreinstatedDisputeExposure);
        if (remainingResult.IsError) return remainingResult.Errors;

        var remaining = remainingResult.Value;
        if (requestedAmount.Amount > remaining.Amount)
            return Error.Conflict("Refundability.ExceedsRemaining",
                $"Requested refund amount ({requestedAmount.Amount} {requestedAmount.Currency}) exceeds remaining refundable ({remaining.Amount} {remaining.Currency}).");

        var afterReservation = Money.Create(
            remaining.Amount - requestedAmount.Amount,
            settlementGross.Currency,
            allowZero: true);
        if (afterReservation.IsError) return afterReservation.Errors;

        return new RefundabilityDecision(remaining, requestedAmount, afterReservation.Value);
    }
}
