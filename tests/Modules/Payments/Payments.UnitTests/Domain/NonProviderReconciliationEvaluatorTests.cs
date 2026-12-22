using AlphaZero.Modules.Payments.Domain.Reconciliation;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class NonProviderReconciliationEvaluatorTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LedgerInternal_clean_balanced_ledger_emits_no_findings()
    {
        var txId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();

        var entries = new[]
        {
            new LedgerEntrySnapshot(
                entryId, "Capture", tenantId, providerAccountId, txId, ProviderTransactionExists: true,
                [
                    new LedgerLineSnapshot(Guid.NewGuid(), entryId, Guid.NewGuid(), "Debit", 100.00m, "USD", tenantId, null, "ProviderAsset", true),
                    new LedgerLineSnapshot(Guid.NewGuid(), entryId, Guid.NewGuid(), "Credit", 80.00m, "USD", tenantId, tenantId, "AcademyPayable", true),
                    new LedgerLineSnapshot(Guid.NewGuid(), entryId, Guid.NewGuid(), "Credit", 20.00m, "USD", tenantId, null, "PlatformRevenue", true)
                ])
        };

        var transactions = new[]
        {
            new ProviderTransactionLedgerSnapshot(
                txId, providerAccountId, "tx-1", "Capture", "Incoming", 100.00m, "USD", 2.50m, Now.AddMinutes(-5), ["Capture"])
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateLedgerInternal(entries, transactions, []);
        findings.Should().BeEmpty();
    }

    [Fact]
    public void LedgerInternal_detects_unbalanced_entry_minor_units_missing_tx_entry_and_orphans()
    {
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var unbalancedEntryId = Guid.NewGuid();
        var singleLineEntryId = Guid.NewGuid();
        var mixedEntryId = Guid.NewGuid();
        var orphanEntryId = Guid.NewGuid();
        var missingEntryTxId = Guid.NewGuid();
        var wrongEntryTxId = Guid.NewGuid();
        var orphanLineId = Guid.NewGuid();

        var entries = new[]
        {
            new LedgerEntrySnapshot(
                unbalancedEntryId, "Capture", tenantId, providerAccountId, wrongEntryTxId, true,
                [
                    new LedgerLineSnapshot(Guid.NewGuid(), unbalancedEntryId, Guid.NewGuid(), "Debit", 100.005m, "USD", tenantId, null, "ProviderAsset", true),
                    new LedgerLineSnapshot(Guid.NewGuid(), unbalancedEntryId, Guid.NewGuid(), "Credit", 90.00m, "USD", Guid.NewGuid(), null, "PlatformRevenue", true)
                ]),
            new LedgerEntrySnapshot(
                singleLineEntryId, "ManualAdjustment", tenantId, providerAccountId, null, true,
                [
                    new LedgerLineSnapshot(Guid.NewGuid(), singleLineEntryId, Guid.NewGuid(), "Debit", 10m, "USD", tenantId, null, "ProviderAsset", true)
                ]),
            new LedgerEntrySnapshot(
                mixedEntryId, "ManualAdjustment", tenantId, providerAccountId, null, true,
                [
                    new LedgerLineSnapshot(Guid.NewGuid(), mixedEntryId, Guid.NewGuid(), "Debit", 10m, "USD", tenantId, null, "ProviderAsset", true),
                    new LedgerLineSnapshot(Guid.NewGuid(), mixedEntryId, Guid.NewGuid(), "Credit", 10m, "EUR", tenantId, null, "ProviderAsset", true)
                ]),
            new LedgerEntrySnapshot(
                orphanEntryId, "Capture", tenantId, providerAccountId, Guid.NewGuid(), ProviderTransactionExists: false,
                [
                    new LedgerLineSnapshot(Guid.NewGuid(), orphanEntryId, Guid.NewGuid(), "Debit", 10m, "USD", tenantId, null, "ProviderAsset", true),
                    new LedgerLineSnapshot(Guid.NewGuid(), orphanEntryId, Guid.NewGuid(), "Credit", 10m, "USD", tenantId, null, "PlatformRevenue", true)
                ])
        };

        var transactions = new[]
        {
            new ProviderTransactionLedgerSnapshot(missingEntryTxId, providerAccountId, "tx-missing", "Capture", "Incoming", 50m, "USD", 0m, Now, []),
            new ProviderTransactionLedgerSnapshot(wrongEntryTxId, providerAccountId, "tx-wrong", "Payout", "Outgoing", 50.123m, "USD", 0m, Now, ["Capture"])
        };

        var orphanLines = new[]
        {
            new LedgerLineSnapshot(orphanLineId, Guid.NewGuid(), Guid.NewGuid(), "Debit", 5m, "USD", null, null, null, true)
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateLedgerInternal(entries, transactions, orphanLines);

        findings.Should().Contain(f => f.Kind == "UnbalancedLedgerEntry" && f.AggregateId == unbalancedEntryId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "MinorUnitViolation" && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "TenantScopeMismatch" && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "InvalidLedgerEntry" && f.AggregateId == singleLineEntryId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "MixedCurrencyLedgerEntry" && f.AggregateId == mixedEntryId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "OrphanLedgerEntry" && f.AggregateId == orphanEntryId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "OrphanLedgerLine" && f.AggregateId == orphanLineId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "MissingLedgerEntryForTransaction" && f.AggregateId == missingEntryTxId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().Contain(f => f.Kind == "UnexpectedLedgerEntryType" && f.AggregateId == wrongEntryTxId && f.Severity == ReconciliationFindingSeverity.Warning);
    }

    [Fact]
    public void MirrorVsCourses_emits_critical_for_sellable_mismatches_and_warning_or_info_for_others()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();

        var matchPlanId = Guid.NewGuid();
        var sellableUnavailablePlanId = Guid.NewGuid();
        var sellableMissingPlanId = Guid.NewGuid();
        var sellableArnMismatchPlanId = Guid.NewGuid();
        var unavailableNowAvailablePlanId = Guid.NewGuid();
        var versionDriftPlanId = Guid.NewGuid();
        var unmirroredPlanId = Guid.NewGuid();

        var mirrors = new[]
        {
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", matchPlanId, $"arn:plan:{matchPlanId}", "Available", 2),
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", sellableUnavailablePlanId, $"arn:plan:{sellableUnavailablePlanId}", "Available", 1),
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", sellableMissingPlanId, $"arn:plan:{sellableMissingPlanId}", "Available", 1),
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", sellableArnMismatchPlanId, "arn:plan:wrong", "Available", 1),
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", unavailableNowAvailablePlanId, $"arn:plan:{unavailableNowAvailablePlanId}", "Unavailable", 1),
            new MirrorProductSnapshot(Guid.NewGuid(), tenantId, "CoursePlan", versionDriftPlanId, $"arn:plan:{versionDriftPlanId}", "Available", 1)
        };

        var sourcePlans = new[]
        {
            new SourceCoursePlanSnapshot(tenantId, courseId, matchPlanId, $"arn:plan:{matchPlanId}", "Available", 2),
            new SourceCoursePlanSnapshot(tenantId, courseId, sellableUnavailablePlanId, $"arn:plan:{sellableUnavailablePlanId}", "Unavailable", 3),
            new SourceCoursePlanSnapshot(tenantId, courseId, sellableArnMismatchPlanId, $"arn:plan:{sellableArnMismatchPlanId}", "Available", 1),
            new SourceCoursePlanSnapshot(tenantId, courseId, unavailableNowAvailablePlanId, $"arn:plan:{unavailableNowAvailablePlanId}", "Available", 2),
            new SourceCoursePlanSnapshot(tenantId, courseId, versionDriftPlanId, $"arn:plan:{versionDriftPlanId}", "Available", 4),
            new SourceCoursePlanSnapshot(tenantId, courseId, unmirroredPlanId, $"arn:plan:{unmirroredPlanId}", "Available", 1)
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateMirrorVsCourses(mirrors, sourcePlans);

        findings.Should().ContainSingle(f => f.Kind == "SellableMirrorUnavailableInSource" && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().ContainSingle(f => f.Kind == "MirrorMissingInSource" && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().ContainSingle(f => f.Kind == "MirrorArnMismatch" && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().ContainSingle(f => f.Kind == "MirrorStaleUnavailable" && f.Severity == ReconciliationFindingSeverity.Warning);
        findings.Should().ContainSingle(f => f.Kind == "MirrorVersionDrift" && f.Severity == ReconciliationFindingSeverity.Warning);
        findings.Should().ContainSingle(f => f.Kind == "SourcePlanNotMirrored" && f.Severity == ReconciliationFindingSeverity.Info && f.AggregateId == unmirroredPlanId);
    }

    [Fact]
    public void StaleSessions_flags_expired_sla_and_missing_external_id_past_grace()
    {
        var tenantId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var freshId = Guid.NewGuid();
        var staleSlaId = Guid.NewGuid();
        var missingExtId = Guid.NewGuid();

        var sessions = new[]
        {
            new PendingSessionSnapshot(freshId, tenantId, accountId, "cs_fresh", Now.AddHours(-1)),
            new PendingSessionSnapshot(staleSlaId, tenantId, accountId, "cs_stale", Now.AddHours(-25)),
            new PendingSessionSnapshot(missingExtId, tenantId, accountId, null, Now.AddMinutes(-30))
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateStaleSessions(
            sessions, Now, TimeSpan.FromHours(24), TimeSpan.FromMinutes(15));

        findings.Should().HaveCount(2);
        findings.Should().Contain(f => f.Kind == "StalePendingCheckoutSession" && f.AggregateId == staleSlaId && f.Severity == ReconciliationFindingSeverity.Warning);
        findings.Should().Contain(f => f.Kind == "StaleCheckoutSessionMissingExternalId" && f.AggregateId == missingExtId && f.Severity == ReconciliationFindingSeverity.Warning);
    }

    [Fact]
    public void UnappliedReceipts_flags_aging_movements_cases_and_ledger_balance_mismatch()
    {
        var accountId = Guid.NewGuid();
        var unappliedAccountId = Guid.NewGuid();
        var agingTxId = Guid.NewGuid();
        var appliedTxId = Guid.NewGuid();
        var agingCaseId = Guid.NewGuid();

        var movements = new[]
        {
            new UnappliedMovementSnapshot(agingTxId, accountId, "tx-old", 100m, "USD", Now.AddHours(-72), HasAppliedOrReturnedEntry: false, NetUnappliedLedgerAmount: 100m),
            new UnappliedMovementSnapshot(appliedTxId, accountId, "tx-applied", 50m, "USD", Now.AddHours(-72), HasAppliedOrReturnedEntry: true, NetUnappliedLedgerAmount: 0m)
        };

        var openCases = new[]
        {
            new UnappliedReviewCaseSnapshot(agingCaseId, accountId, "Open", 100m, "USD", Now.AddHours(-50))
        };

        var mismatchBalances = new[]
        {
            new UnappliedAccountBalanceSnapshot(unappliedAccountId, accountId, "USD", LedgerCreditMinusDebit: 125m)
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateUnappliedReceipts(
            movements, openCases, mismatchBalances, Now, TimeSpan.FromHours(48));

        findings.Should().ContainSingle(f => f.Kind == "AgingUnappliedMovement" && f.AggregateId == agingTxId && f.Severity == ReconciliationFindingSeverity.Warning);
        findings.Should().ContainSingle(f => f.Kind == "AgingUnappliedReviewCase" && f.AggregateId == agingCaseId && f.Severity == ReconciliationFindingSeverity.Warning);
        findings.Should().ContainSingle(f => f.Kind == "UnappliedFundsBalanceMismatch" && f.AggregateId == unappliedAccountId && f.Severity == ReconciliationFindingSeverity.Critical);
        findings.Should().NotContain(f => f.AggregateId == appliedTxId);
    }

    [Fact]
    public void NegativePayables_flags_only_negative_balances_as_critical()
    {
        var positiveId = Guid.NewGuid();
        var zeroId = Guid.NewGuid();
        var negativeId = Guid.NewGuid();

        var payables = new[]
        {
            new AcademyPayableBalanceSnapshot(positiveId, Guid.NewGuid(), Guid.NewGuid(), "USD", 50m),
            new AcademyPayableBalanceSnapshot(zeroId, Guid.NewGuid(), Guid.NewGuid(), "USD", 0m),
            new AcademyPayableBalanceSnapshot(negativeId, Guid.NewGuid(), Guid.NewGuid(), "USD", -12.50m)
        };

        var findings = NonProviderReconciliationEvaluator.EvaluateNegativePayables(payables);

        findings.Should().ContainSingle();
        findings[0].Kind.Should().Be("NegativePayable");
        findings[0].Severity.Should().Be(ReconciliationFindingSeverity.Critical);
        findings[0].AggregateId.Should().Be(negativeId);
    }
}
