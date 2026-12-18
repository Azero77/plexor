using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class RefundDomainTests
{
    [Fact]
    public void CreateFromProviderSupport_creates_pending_refund_with_immutable_intent_and_event()
    {
        var now = DateTime.UtcNow;
        var amount = Money.Create(25m, "SYP").Value;

        var result = Refund.CreateFromProviderSupport(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            amount,
            RefundReasonCode.RequestedByCustomer,
            revokeAccess: true,
            "Support-confirmed partial reversal",
            now);

        result.IsError.Should().BeFalse();
        var refund = result.Value;
        refund.Status.Should().Be(RefundStatus.Pending);
        refund.Source.Should().Be(RefundSource.ProviderSupport);
        refund.ReasonCode.Should().Be(RefundReasonCode.RequestedByCustomer);
        refund.RevokeAccess.Should().BeTrue();
        refund.Amount.Should().Be(amount);
        refund.ProviderFeeRefunded.Amount.Should().Be(0m);
        refund.CompletedAt.Should().BeNull();
        refund.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<RefundCreatedDomainEvent>();
    }

    [Fact]
    public void Succeed_transitions_pending_to_succeeded_with_tripwire_and_guards_terminal_retransition()
    {
        var now = DateTime.UtcNow;
        var refund = Refund.CreateFromProviderSupport(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Money.Create(50m, "SYP").Value,
            RefundReasonCode.Duplicate,
            revokeAccess: false,
            null,
            now).Value;

        var txId = Guid.NewGuid();
        var succeed = refund.Succeed(txId, now.AddMinutes(5));

        succeed.IsError.Should().BeFalse();
        refund.Status.Should().Be(RefundStatus.Succeeded);
        refund.ExpectedPreviousStatus.Should().Be(RefundStatus.Pending);
        refund.ProviderTransactionId.Should().Be(txId);
        refund.CompletedAt.Should().Be(now.AddMinutes(5));
        refund.DomainEvents.Should().Contain(e => e is RefundSucceededDomainEvent);

        var secondTransition = refund.Fail(now.AddMinutes(6));
        secondTransition.IsError.Should().BeTrue();
        secondTransition.FirstError.Type.Should().Be(ErrorType.Conflict);
    }

    [Fact]
    public void Fail_transitions_pending_to_failed_and_blocks_subsequent_succeed()
    {
        var now = DateTime.UtcNow;
        var refund = Refund.CreateFromProviderSupport(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Money.Create(50m, "SYP").Value,
            RefundReasonCode.Fraudulent,
            revokeAccess: true,
            "Chargeback prevention",
            now).Value;

        var fail = refund.Fail(now.AddMinutes(2));

        fail.IsError.Should().BeFalse();
        refund.Status.Should().Be(RefundStatus.Failed);
        refund.ExpectedPreviousStatus.Should().Be(RefundStatus.Pending);
        refund.CompletedAt.Should().Be(now.AddMinutes(2));
        refund.DomainEvents.Should().Contain(e => e is RefundFailedDomainEvent);

        var succeedAfterFail = refund.Succeed(Guid.NewGuid(), now.AddMinutes(3));
        succeedAfterFail.IsError.Should().BeTrue();
        succeedAfterFail.FirstError.Type.Should().Be(ErrorType.Conflict);
    }
}
