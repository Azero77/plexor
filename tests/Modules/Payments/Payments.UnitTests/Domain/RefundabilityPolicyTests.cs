using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class RefundabilityPolicyTests
{
    [Fact]
    public void Evaluate_allows_request_below_and_at_remaining_refundable_cap()
    {
        var gross = Money.Create(100m, "USD").Value;
        var pendingAndSucceeded = Money.Create(30m, "USD", allowZero: true).Value;
        var disputeExposure = Money.Create(20m, "USD", allowZero: true).Value;

        var belowCap = RefundabilityPolicy.Evaluate(
            gross, pendingAndSucceeded, disputeExposure, Money.Create(40m, "USD").Value);

        belowCap.IsError.Should().BeFalse();
        belowCap.Value.RemainingRefundable.Amount.Should().Be(50m);
        belowCap.Value.RemainingAfterReservation.Amount.Should().Be(10m);

        var atCap = RefundabilityPolicy.Evaluate(
            gross, pendingAndSucceeded, disputeExposure, Money.Create(50m, "USD").Value);

        atCap.IsError.Should().BeFalse();
        atCap.Value.RemainingRefundable.Amount.Should().Be(50m);
        atCap.Value.RemainingAfterReservation.Amount.Should().Be(0m);
    }

    [Fact]
    public void Evaluate_rejects_request_above_remaining_refundable_cap_including_dispute_exposure()
    {
        var gross = Money.Create(100m, "USD").Value;
        var pendingAndSucceeded = Money.Create(30m, "USD", allowZero: true).Value;
        var disputeExposure = Money.Create(20m, "USD", allowZero: true).Value;

        var aboveCap = RefundabilityPolicy.Evaluate(
            gross, pendingAndSucceeded, disputeExposure, Money.Create(50.01m, "USD").Value);

        aboveCap.IsError.Should().BeTrue();
        aboveCap.FirstError.Type.Should().Be(ErrorType.Conflict);
        aboveCap.FirstError.Code.Should().Be("Refundability.ExceedsRemaining");

        var fullyExposed = RefundabilityPolicy.Evaluate(
            gross,
            Money.Create(0m, "USD", allowZero: true).Value,
            Money.Create(100m, "USD", allowZero: true).Value,
            Money.Create(1m, "USD").Value);

        fullyExposed.IsError.Should().BeTrue();
        fullyExposed.FirstError.Code.Should().Be("Refundability.ExceedsRemaining");
    }

    [Fact]
    public void Evaluate_rejects_currency_mismatch_or_non_positive_request()
    {
        var gross = Money.Create(100m, "USD").Value;
        var zeroUsd = Money.Create(0m, "USD", allowZero: true).Value;

        var mismatch = RefundabilityPolicy.Evaluate(
            gross, zeroUsd, zeroUsd, Money.Create(10m, "SYP").Value);
        mismatch.IsError.Should().BeTrue();
        mismatch.FirstError.Type.Should().Be(ErrorType.Validation);

        var zeroRequest = RefundabilityPolicy.Evaluate(
            gross, zeroUsd, zeroUsd, Money.Create(0m, "USD", allowZero: true).Value);
        zeroRequest.IsError.Should().BeTrue();
        zeroRequest.FirstError.Type.Should().Be(ErrorType.Validation);
    }

    [Fact]
    public void RemainingRefundable_clamps_to_zero_when_dispute_exposure_exceeds_unrefunded_gross()
    {
        var gross = Money.Create(100m, "USD").Value;
        var pendingAndSucceeded = Money.Create(60m, "USD", allowZero: true).Value;
        var disputeExposure = Money.Create(60m, "USD", allowZero: true).Value;

        var remaining = RefundabilityPolicy.ComputeRemainingRefundable(gross, pendingAndSucceeded, disputeExposure);
        remaining.IsError.Should().BeFalse();
        remaining.Value.Amount.Should().Be(0m);
        remaining.Value.Currency.Should().Be("USD");

        var rawRemaining = RefundabilityPolicy.ComputeRawRemainingAmount(gross, pendingAndSucceeded, disputeExposure);
        rawRemaining.IsError.Should().BeFalse();
        rawRemaining.Value.Should().Be(-20m);
    }
}
