using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class DisputeDomainTests
{
    [Fact]
    public void OpenFromProvider_initializes_open_dispute_with_zero_fee_and_validates_inputs()
    {
        var now = DateTime.UtcNow;
        var usd50 = Money.Create(50m, "USD").Value;

        Dispute.OpenFromProvider(Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_1", "fraudulent", usd50, now)
            .IsError.Should().BeTrue();
        Dispute.OpenFromProvider(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "", "fraudulent", usd50, now)
            .IsError.Should().BeTrue();
        Dispute.OpenFromProvider(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_1", "", usd50, now)
            .IsError.Should().BeTrue();
        Dispute.OpenFromProvider(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_1", "fraudulent", Money.Create(0m, "USD", allowZero: true).Value, now)
            .IsError.Should().BeTrue();

        var created = Dispute.OpenFromProvider(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_1", "fraudulent", usd50, now);
        created.IsError.Should().BeFalse();

        var dispute = created.Value;
        dispute.Status.Should().Be(DisputeStatus.Open);
        dispute.ProviderDisputeFee.Amount.Should().Be(0m);
        dispute.ProviderDisputeFee.Currency.Should().Be("USD");
        dispute.ResolvedAt.Should().BeNull();
        dispute.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<DisputeOpenedDomainEvent>();
    }

    [Fact]
    public void RecordFundsWithdrawn_stamps_fee_once_preserves_idempotency_and_rejects_changes_or_won()
    {
        var now = DateTime.UtcNow;
        var dispute = Dispute.OpenFromProvider(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_2", "product_not_received",
            Money.Create(100m, "USD").Value, now).Value;

        var fee15 = Money.Create(15m, "USD").Value;
        var withdraw1 = dispute.RecordFundsWithdrawn(fee15, now.AddMinutes(5));
        withdraw1.IsError.Should().BeFalse();
        dispute.ProviderDisputeFee.Should().Be(fee15);
        dispute.PendingFeeStamp.Should().BeTrue();
        dispute.DomainEvents.Should().Contain(e => e is DisputeFundsWithdrawnDomainEvent);

        // Idempotent replay with same fee
        var replay = dispute.RecordFundsWithdrawn(fee15, now.AddMinutes(6));
        replay.IsError.Should().BeFalse();

        // Different fee rejected
        var differentFee = dispute.RecordFundsWithdrawn(Money.Create(20m, "USD").Value, now.AddMinutes(7));
        differentFee.IsError.Should().BeTrue();
        differentFee.FirstError.Code.Should().Be("Dispute.FeeImmutable");

        // Won dispute rejects withdrawal
        dispute.ResolveWon(now.AddHours(1)).IsError.Should().BeFalse();
        var afterWon = dispute.RecordFundsWithdrawn(fee15, now.AddHours(2));
        afterWon.IsError.Should().BeTrue();
        afterWon.FirstError.Type.Should().Be(ErrorType.Conflict);
    }

    [Fact]
    public void Resolve_transitions_open_to_won_or_lost_and_reconstitute_round_trips()
    {
        var now = DateTime.UtcNow;
        var dispute = Dispute.OpenFromProvider(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_3", "general",
            Money.Create(80m, "USD").Value, now).Value;

        var reinstateOpen = dispute.RecordFundsReinstated(now.AddMinutes(10), Money.Create(15m, "USD").Value);
        reinstateOpen.IsError.Should().BeFalse();
        dispute.DomainEvents.Should().Contain(e => e is DisputeFundsReinstatedDomainEvent);

        var won = dispute.ResolveWon(now.AddHours(1), outcomeNotes: "won");
        won.IsError.Should().BeFalse();
        dispute.Status.Should().Be(DisputeStatus.Won);
        dispute.ExpectedPreviousStatus.Should().Be(DisputeStatus.Open);
        dispute.ResolvedAt.Should().Be(AlphaZero.Modules.Payments.Domain.PaymentTimestamps.NormalizeUtc(now.AddHours(1)));
        dispute.DomainEvents.Should().Contain(e => e is DisputeResolvedDomainEvent);

        // Double resolution rejected
        dispute.ResolveLost(now.AddHours(2)).IsError.Should().BeTrue();

        // Reconstitute round-trip
        var hydrated = Dispute.Reconstitute(
            dispute.Id, dispute.PurchaseId, dispute.TenantId, dispute.ProviderAccountId,
            dispute.ExternalDisputeId, dispute.Status, dispute.Reason, dispute.Amount,
            dispute.ProviderDisputeFee, dispute.OpenedAt, dispute.ResolvedAt,
            dispute.ResolvedByUserId, dispute.OutcomeNotes);
        hydrated.Status.Should().Be(DisputeStatus.Won);
        hydrated.ExpectedPreviousStatus.Should().BeNull();
        hydrated.PendingFeeStamp.Should().BeFalse();
        hydrated.DomainEvents.Should().BeEmpty();

        // Lost dispute rejects reinstatement
        var lostDispute = Dispute.OpenFromProvider(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "dp_4", "fraudulent",
            Money.Create(80m, "USD").Value, now).Value;
        lostDispute.ResolveLost(now.AddMinutes(5)).IsError.Should().BeFalse();
        lostDispute.RecordFundsReinstated(now.AddMinutes(10)).IsError.Should().BeTrue();
        // Lost dispute allows one-time fee stamp (out-of-order closed -> funds_withdrawn)
        lostDispute.RecordFundsWithdrawn(Money.Create(15m, "USD").Value, now.AddMinutes(15)).IsError.Should().BeFalse();
        lostDispute.ProviderDisputeFee.Amount.Should().Be(15m);
    }

    [Fact]
    public void Purchase_RecordLostDispute_handles_partial_full_and_over_gross_external_truth()
    {
        var now = DateTime.UtcNow;
        var purchase = Purchase.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "Course",
            Money.Create(100m, "USD").Value, Money.Create(100m, "USD").Value, null,
            Money.Create(3.20m, "USD").Value, 0.25m, "pi_disp_1", PurchaseStatus.Paid, now, null);

        // Partial dispute lost (40 < 100) -> PartiallyRefunded
        purchase.RecordLostDispute(Money.Create(40m, "USD").Value, 40m, now.AddMinutes(5)).IsError.Should().BeFalse();
        purchase.Status.Should().Be(PurchaseStatus.PartiallyRefunded);
        purchase.RefundedAt.Should().BeNull();

        // Already refunded purchase + lost dispute (over-gross 150 > 100) -> succeeds cleanly
        var refundedPurchase = Purchase.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "Course",
            Money.Create(100m, "USD").Value, Money.Create(100m, "USD").Value, null,
            Money.Create(3.20m, "USD").Value, 0.25m, "pi_disp_2", PurchaseStatus.PartiallyRefunded, now, null);

        var overGross = refundedPurchase.RecordLostDispute(Money.Create(100m, "USD").Value, 150m, now.AddMinutes(10));
        overGross.IsError.Should().BeFalse();
        refundedPurchase.Status.Should().Be(PurchaseStatus.Refunded);
        refundedPurchase.RefundedAt.Should().Be(now.AddMinutes(10));
    }

    [Fact]
    public void LedgerPostingFactory_DisputeLoss_and_DisputeWon_build_balanced_pro_rata_postings_with_optional_fees()
    {
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var txWithdraw = Guid.NewGuid();
        var txReinstate = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var disputeId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var revenueId = Guid.NewGuid();
        var feeId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        // Partial dispute 33.33 USD at 0.25 commission share + 15.00 USD fee
        var lossResult = LedgerPostingFactory.DisputeLoss(
            Guid.NewGuid(), tenantId, providerAccountId, txWithdraw, purchaseId, disputeId,
            Money.Create(33.33m, "USD").Value, Money.Create(15.00m, "USD").Value, 0.25m,
            assetId, payableId, revenueId, feeId, now);
        lossResult.IsError.Should().BeFalse();
        var loss = lossResult.Value;
        loss.Type.Should().Be(LedgerEntryType.DisputeLoss);
        loss.DisputeId.Should().Be(disputeId);
        loss.RefundId.Should().BeNull();
        loss.Lines.Where(l => l.Direction == LedgerDirection.Debit).Sum(l => l.Amount.Amount)
            .Should().Be(loss.Lines.Where(l => l.Direction == LedgerDirection.Credit).Sum(l => l.Amount.Amount));
        loss.Lines.Single(l => l.AccountRole == LedgerAccountRole.PlatformRevenue).Amount.Amount.Should().Be(8.33m);
        loss.Lines.Single(l => l.AccountRole == LedgerAccountRole.AcademyPayable).Amount.Amount.Should().Be(25.00m);
        loss.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderFees).Amount.Amount.Should().Be(15.00m);
        loss.Lines.Where(l => l.AccountRole == LedgerAccountRole.ProviderAsset && l.Direction == LedgerDirection.Credit)
            .Sum(l => l.Amount.Amount).Should().Be(48.33m);

        // DisputeWon without refunded fee: only principal restored
        var wonNoFee = LedgerPostingFactory.DisputeWon(
            Guid.NewGuid(), tenantId, providerAccountId, txReinstate, purchaseId, disputeId,
            Money.Create(33.33m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value, 0.25m,
            assetId, payableId, revenueId, feeId, now);
        wonNoFee.IsError.Should().BeFalse();
        wonNoFee.Value.Type.Should().Be(LedgerEntryType.DisputeWon);
        wonNoFee.Value.Lines.Should().NotContain(l => l.AccountRole == LedgerAccountRole.ProviderFees);
        wonNoFee.Value.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderAsset).Amount.Amount.Should().Be(33.33m);

        // DisputeWon WITH refunded fee 15.00 USD
        var wonWithFee = LedgerPostingFactory.DisputeWon(
            Guid.NewGuid(), tenantId, providerAccountId, txReinstate, purchaseId, disputeId,
            Money.Create(33.33m, "USD").Value, Money.Create(15.00m, "USD").Value, 0.25m,
            assetId, payableId, revenueId, feeId, now);
        wonWithFee.IsError.Should().BeFalse();
        wonWithFee.Value.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderFees && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(15.00m);
        wonWithFee.Value.Lines.Where(l => l.Direction == LedgerDirection.Debit).Sum(l => l.Amount.Amount)
            .Should().Be(48.33m);

        // Missing feeAccountId when fee > 0 is rejected cleanly
        var lossMissingFeeAccount = LedgerPostingFactory.DisputeLoss(
            Guid.NewGuid(), tenantId, providerAccountId, txWithdraw, purchaseId, disputeId,
            Money.Create(33.33m, "USD").Value, Money.Create(15.00m, "USD").Value, 0.25m,
            assetId, payableId, revenueId, Guid.Empty, now);
        lossMissingFeeAccount.IsError.Should().BeTrue();
        lossMissingFeeAccount.FirstError.Code.Should().Be("LedgerPosting.DisputeLossInputs");

        var wonMissingFeeAccount = LedgerPostingFactory.DisputeWon(
            Guid.NewGuid(), tenantId, providerAccountId, txReinstate, purchaseId, disputeId,
            Money.Create(33.33m, "USD").Value, Money.Create(15.00m, "USD").Value, 0.25m,
            assetId, payableId, revenueId, Guid.Empty, now);
        wonMissingFeeAccount.IsError.Should().BeTrue();
        wonMissingFeeAccount.FirstError.Code.Should().Be("LedgerPosting.DisputeWonInputs");
    }
}
