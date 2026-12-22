using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class ManualCorrectionDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void OpenManualCorrection_accepts_balanced_positive_minor_unit_lines()
    {
        var debitAccountId = Guid.NewGuid();
        var creditAccountId = Guid.NewGuid();
        var lines = new[]
        {
            new ManualAdjustmentLine(debitAccountId, LedgerDirection.Debit, Money.Create(25.50m, "USD").Value),
            new ManualAdjustmentLine(creditAccountId, LedgerDirection.Credit, Money.Create(25.50m, "USD").Value)
        };

        var result = PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Money.Create(25.50m, "USD").Value,
            lines,
            Guid.NewGuid(),
            "ticket-42",
            "https://evidence.example/case-42",
            Now);

        result.IsError.Should().BeFalse();
        result.Value.Type.Should().Be(PaymentReviewCaseType.ManualCorrection);
        result.Value.Status.Should().Be(PaymentReviewCaseStatus.Open);
        result.Value.AdjustmentLines.Should().HaveCount(2);
    }

    [Fact]
    public void OpenManualCorrection_rejects_unbalanced_lines()
    {
        var lines = new[]
        {
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Debit, Money.Create(25.00m, "USD").Value),
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Credit, Money.Create(24.99m, "USD").Value)
        };

        var result = PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Money.Create(25.00m, "USD").Value,
            lines,
            Guid.NewGuid(),
            null,
            "ev-unbalanced",
            Now);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("PaymentReviewCase.AdjustmentLinesUnbalanced");
    }

    [Fact]
    public void OpenManualCorrection_rejects_fewer_than_two_lines_and_currency_mismatch_and_empty_tenant()
    {
        var single = new[]
        {
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Debit, Money.Create(10m, "USD").Value)
        };
        PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Money.Create(10m, "USD").Value,
            single, Guid.NewGuid(), null, "ev-1", Now)
            .FirstError.Code.Should().Be("PaymentReviewCase.AdjustmentLines");

        var wrongCurrency = new[]
        {
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Debit, Money.Create(10m, "USD").Value),
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Credit, Money.Create(10m, "EUR").Value)
        };
        PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Money.Create(10m, "USD").Value,
            wrongCurrency, Guid.NewGuid(), null, "ev-2", Now)
            .FirstError.Code.Should().Be("PaymentReviewCase.AdjustmentLinesCurrency");

        var balanced = new[]
        {
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Debit, Money.Create(10m, "USD").Value),
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Credit, Money.Create(10m, "USD").Value)
        };
        PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), Money.Create(10m, "USD").Value,
            balanced, Guid.NewGuid(), null, "ev-3", Now)
            .FirstError.Code.Should().Be("PaymentReviewCase.Tenant");
    }

    [Fact]
    public void Approve_rejects_same_actor_and_ResolveManualCorrection_transitions_from_approved()
    {
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        var lines = new[]
        {
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Debit, Money.Create(10m, "USD").Value),
            new ManualAdjustmentLine(Guid.NewGuid(), LedgerDirection.Credit, Money.Create(10m, "USD").Value)
        };

        var reviewCase = PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Money.Create(10m, "USD").Value,
            lines, makerId, null, "ev-maker-checker", Now).Value;

        var sameActor = reviewCase.Approve(makerId, Now.AddMinutes(1));
        sameActor.IsError.Should().BeTrue();
        sameActor.FirstError.Code.Should().Be("PaymentReviewCase.MakerCheckerViolation");

        var resolveBeforeApprove = reviewCase.ResolveManualCorrection("premature", Now.AddMinutes(2));
        resolveBeforeApprove.IsError.Should().BeTrue();
        resolveBeforeApprove.FirstError.Code.Should().Be("PaymentReviewCase.NotApproved");

        reviewCase.Approve(checkerId, Now.AddMinutes(3)).IsError.Should().BeFalse();
        reviewCase.Status.Should().Be(PaymentReviewCaseStatus.Approved);

        reviewCase.ResolveManualCorrection("Adjusted fee misposting", Now.AddMinutes(4)).IsError.Should().BeFalse();
        reviewCase.Status.Should().Be(PaymentReviewCaseStatus.Resolved);
        reviewCase.ResolvedAt.Should().Be(Now.AddMinutes(4));
    }
}
