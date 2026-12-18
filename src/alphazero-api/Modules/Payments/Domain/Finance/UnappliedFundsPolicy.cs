using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Finance;

public sealed record UnappliedFundsDecision(
    decimal RemainingUnapplied,
    decimal RequestedAmount);

/// <summary>
/// Pure Domain policy for Unapplied Funds availability net of Approved unresolved cases.
/// </summary>
public static class UnappliedFundsPolicy
{
    public static decimal RemainingUnapplied(
        decimal ledgerUnappliedBalance,
        decimal approvedUnresolvedTotal) =>
        ledgerUnappliedBalance - approvedUnresolvedTotal;

    public static bool CanReserve(
        decimal ledgerUnappliedBalance,
        decimal approvedUnresolvedTotal,
        decimal requestedAmount) =>
        requestedAmount > 0m && requestedAmount <= RemainingUnapplied(ledgerUnappliedBalance, approvedUnresolvedTotal);

    public static ErrorOr<UnappliedFundsDecision> Evaluate(
        decimal ledgerUnappliedBalance,
        decimal approvedUnresolvedTotal,
        decimal requestedAmount,
        string errorCode = "PaymentReview.InsufficientUnappliedBalance",
        string? errorDescription = null)
    {
        if (requestedAmount <= 0m)
        {
            return Error.Validation("PaymentReview.InvalidAmount",
                "Requested unapplied funds amount must be positive.");
        }

        var remaining = RemainingUnapplied(ledgerUnappliedBalance, approvedUnresolvedTotal);
        if (requestedAmount > remaining)
        {
            return Error.Conflict(
                errorCode,
                errorDescription ?? $"Requested amount ({requestedAmount}) exceeds available unapplied balance ({remaining}).");
        }

        return new UnappliedFundsDecision(remaining, requestedAmount);
    }
}
