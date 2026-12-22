using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class RefundDomainTests
{
    [Fact]
    public void CreateFromApprovedRequest_and_CreateFromProviderNotice_initialize_expected_sources_and_stamps()
    {
        var now = DateTime.UtcNow;
        var approverId = Guid.NewGuid();
        var usd50 = Money.Create(50m, "USD").Value;

        var platformRefund = Refund.CreateFromApprovedRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), approverId,
            usd50, RefundReasonCode.RequestedByCustomer, revokeAccess: false, "Approved request", now).Value;

        platformRefund.Source.Should().Be(RefundSource.Platform);
        platformRefund.RequestedByUserId.Should().Be(approverId);
        platformRefund.Status.Should().Be(RefundStatus.Pending);

        platformRefund.StampExternalRefundId("re_stripe_1").IsError.Should().BeFalse();
        platformRefund.ExternalRefundId.Should().Be("re_stripe_1");
        platformRefund.Status.Should().Be(RefundStatus.Pending);
        platformRefund.PendingExternalIdStamp.Should().BeTrue();

        // Idempotent replay with same ID
        platformRefund.StampExternalRefundId("re_stripe_1").IsError.Should().BeFalse();
        // Conflicting ID rejected
        platformRefund.StampExternalRefundId("re_stripe_other").IsError.Should().BeTrue();

        var providerRefund = Refund.CreateFromProviderNotice(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "re_dash_1",
            usd50, RefundReasonCode.Other, revokeAccess: false, "Dashboard refund", now).Value;
        providerRefund.Source.Should().Be(RefundSource.Provider);
        providerRefund.RequestedByUserId.Should().BeNull();
        providerRefund.ExternalRefundId.Should().Be("re_dash_1");
        providerRefund.Status.Should().Be(RefundStatus.Pending);
    }

    [Fact]
    public void RefundRequest_enforces_maker_checker_cancel_ownership_and_terminal_guards()
    {
        var now = DateTime.UtcNow;
        var studentId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var req = RefundRequest.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), studentId, "Changed my mind", "USD", now).Value;

        req.Status.Should().Be(RefundRequestStatus.Requested);
        req.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<RefundRequestedDomainEvent>();

        // Maker == Checker rejected
        var selfApprove = req.Approve(studentId, Money.Create(25m, "USD").Value, Guid.NewGuid(), "self", now.AddMinutes(1));
        selfApprove.IsError.Should().BeTrue();
        selfApprove.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var selfReject = req.Reject(studentId, "self", now.AddMinutes(1));
        selfReject.IsError.Should().BeTrue();
        selfReject.FirstError.Type.Should().Be(ErrorType.Forbidden);

        // Approve transitions Requested -> Approved
        var refundId = Guid.NewGuid();
        var approve = req.Approve(adminId, Money.Create(25m, "USD").Value, refundId, "Approved partial", now.AddMinutes(2));
        approve.IsError.Should().BeFalse();
        req.Status.Should().Be(RefundRequestStatus.Approved);
        req.RefundId.Should().Be(refundId);
        req.ApprovedAmount.Should().Be(25m);
        req.ExpectedPreviousStatus.Should().Be(RefundRequestStatus.Requested);
        req.DomainEvents.Should().Contain(e => e is RefundRequestDecidedDomainEvent);

        // Cannot cancel or reject after Approved
        req.Cancel(studentId, now.AddMinutes(3)).IsError.Should().BeTrue();
        req.Reject(adminId, "late", now.AddMinutes(3)).IsError.Should().BeTrue();

        // Cancel flow
        var cancelReq = RefundRequest.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), studentId, "Cancel me", "USD", now).Value;
        cancelReq.Cancel(Guid.NewGuid(), now.AddMinutes(1)).IsError.Should().BeTrue();
        cancelReq.Cancel(studentId, now.AddMinutes(1)).IsError.Should().BeFalse();
        cancelReq.Status.Should().Be(RefundRequestStatus.Cancelled);
        cancelReq.Approve(adminId, Money.Create(10m, "USD").Value, Guid.NewGuid(), null, now.AddMinutes(2)).IsError.Should().BeTrue();

        // Reconstitute round-trip
        var hydrated = RefundRequest.Reconstitute(
            req.Id, req.PurchaseId, req.TenantId, req.RequestedByUserId, req.Reason, req.Status,
            req.ApprovedAmount, req.Currency, req.DecidedByUserId, req.DecidedAt, req.DecisionNotes,
            req.RefundId, req.CreatedAt);
        hydrated.Status.Should().Be(RefundRequestStatus.Approved);
        hydrated.RefundId.Should().Be(refundId);
    }

    [Fact]
    public void Purchase_RecordConfirmedRefund_accepts_over_gross_external_truth()
    {
        var now = DateTime.UtcNow;
        var purchase = Purchase.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "Course",
            Money.Create(100m, "USD").Value, Money.Create(100m, "USD").Value, null,
            Money.Create(3m, "USD").Value, 0.25m, "pi_1", PurchaseStatus.Paid, now, null);

        var result = purchase.RecordConfirmedRefund(Money.Create(60m, "USD").Value, 120m, now.AddMinutes(5));
        result.IsError.Should().BeFalse();
        purchase.Status.Should().Be(PurchaseStatus.Refunded);
        purchase.RefundedAt.Should().Be(now.AddMinutes(5));
    }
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
