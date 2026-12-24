using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settlements;
using ErrorOr;

namespace Payments.UnitTests.Domain;

public sealed class SettlementDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SettlementPolicy_NonOverlappingHolds_FollowsShortHoldThenReserveThenReleased()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.20m, DisputeHoldDays: 90);
        var captures = new[]
        {
            // Day 2: within ShortHoldDays -> 100% held (90.00)
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-2), 100.00m, 0.10m, 0m, 0m, 0m, false),
            // Day 15: past ShortHoldDays, within DisputeHoldDays -> 20% reserve (18.00)
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-15), 100.00m, 0.10m, 0m, 0m, 0m, false),
            // Day 100: past DisputeHoldDays -> 0% held
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-100), 100.00m, 0.10m, 0m, 0m, 0m, false)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            Currency: "USD",
            UtcNow: Now,
            LedgerBalance: 270.00m,
            PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: false,
            ProviderAccountStatus: ProviderAccountStatus.Active,
            HasUnresolvedCriticalBalanceDrift: false,
            LastDailyReconciliationSyncedUntilUtc: null,
            DailyReconciliationStalenessThreshold: TimeSpan.FromHours(48),
            RouteRisk: route,
            OverrideRisk: null,
            Captures: captures));

        Assert.False(result.IsError);
        var position = result.Value;
        Assert.False(position.IsAccountBlocked);
        Assert.Null(position.AccountBlockReason);
        Assert.Equal(270.00m, position.LedgerBalance);
        Assert.Equal(90.00m, position.ShortHoldAmount);
        Assert.Equal(18.00m, position.RollingReserveAmount);
        Assert.Equal(0m, position.UncoveredCaptureHoldAmount);
        Assert.Equal(0m, position.OpenRefundRequestsPayable);
        Assert.Equal(162.00m, position.SettleableBalance);
    }

    [Fact]
    public void SettlementPolicy_UsesNetRemainingPayableLeg_AndExcludesPendingRefundsFromDoubleCounting()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.25m, DisputeHoldDays: 90);
        var captures = new[]
        {
            // $100 gross, 10% commission = $90 payable. $40 succeeded refund, $20 pending refund -> $40 holdable gross ($36 payable).
            // Age 10d -> 25% reserve on $36 = $9.00.
            // Pending refund payable = $20 - $2 = $18.00.
            // Ledger balance = $90 - $36 (succeeded refund) = $54.00.
            // Settleable = 54 - 18 - 9 = 27.00.
            new SettlementCaptureSnapshot(
                Guid.NewGuid(),
                Now.AddDays(-10),
                SettlementAmount: 100.00m,
                CommissionShare: 0.10m,
                SucceededRefunds: 40.00m,
                PendingRefunds: 20.00m,
                WithdrawnUnreinstatedDisputeExposure: 0m,
                HasOpenRefundRequest: false)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 54.00m, PendingRefundsPayable: 18.00m,
            RequiresDailyReconciliation: false, ProviderAccountStatus.Active, false, null,
            TimeSpan.FromHours(48), route, null, captures));

        Assert.False(result.IsError);
        var p = result.Value;
        Assert.Equal(18.00m, p.PendingRefundsPayable);
        Assert.Equal(0m, p.ShortHoldAmount);
        Assert.Equal(9.00m, p.RollingReserveAmount);
        Assert.Equal(27.00m, p.SettleableBalance);
    }

    [Fact]
    public void SettlementPolicy_OpenRefundRequest_WithholdsRemainingPayableWithoutDoubleCountingHold()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.20m, DisputeHoldDays: 90);
        var captures = new[]
        {
            // $100 gross, 10% commission = $90 payable, within ShortHoldDays, with open RefundRequest.
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-1), 100.00m, 0.10m, 0m, 0m, 0m, true)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 90.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: false, ProviderAccountStatus.Active, false, null,
            TimeSpan.FromHours(48), route, null, captures));

        Assert.False(result.IsError);
        var p = result.Value;
        Assert.Equal(90.00m, p.OpenRefundRequestsPayable);
        Assert.Equal(0m, p.ShortHoldAmount);
        Assert.Equal(0m, p.RollingReserveAmount);
        Assert.Equal(0m, p.SettleableBalance);
    }

    [Fact]
    public void SettlementPolicy_ShamCash_WithholdsOnlyUncoveredCaptures_WhenDailyReconciliationIsFresh()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.20m, DisputeHoldDays: 30);
        var syncedUntil = Now.AddHours(-12);
        var captures = new[]
        {
            // Covered & past DisputeHoldDays -> 0% hold, settleable $90.00
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-40), 100.00m, 0.10m, 0m, 0m, 0m, false),
            // Uncovered (PaidAt > syncedUntil) -> 100% UncoveredCaptureHold ($90.00), NOT also in ShortHold
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddHours(-6), 100.00m, 0.10m, 0m, 0m, 0m, false)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 180.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: true,
            ProviderAccountStatus: ProviderAccountStatus.Active,
            HasUnresolvedCriticalBalanceDrift: false,
            LastDailyReconciliationSyncedUntilUtc: syncedUntil,
            DailyReconciliationStalenessThreshold: TimeSpan.FromHours(48),
            RouteRisk: route,
            OverrideRisk: null,
            Captures: captures));

        Assert.False(result.IsError);
        var p = result.Value;
        Assert.False(p.IsAccountBlocked);
        Assert.Equal(90.00m, p.UncoveredCaptureHoldAmount);
        Assert.Equal(0m, p.ShortHoldAmount);
        Assert.Equal(0m, p.RollingReserveAmount);
        Assert.Equal(90.00m, p.SettleableBalance);
    }

    [Theory]
    [InlineData(ProviderAccountStatus.Degraded, false, 12, "ProviderAccountDegraded")]
    [InlineData(ProviderAccountStatus.Disabled, false, 12, "ProviderAccountDisabled")]
    [InlineData(ProviderAccountStatus.Active, true, 12, "CriticalBalanceDrift")]
    [InlineData(ProviderAccountStatus.Active, false, 49, "DailyReconciliationStale")]
    [InlineData(ProviderAccountStatus.Active, false, -1, "DailyReconciliationMissing")]
    public void SettlementPolicy_ShamCash_BlocksEntirePayable_OnAccountLevelFailure(
        ProviderAccountStatus status,
        bool hasCriticalDrift,
        int syncedHoursAgo,
        string expectedReason)
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 0, ReserveRate: 0m, DisputeHoldDays: 0);
        DateTime? syncedUntil = syncedHoursAgo < 0 ? null : Now.AddHours(-syncedHoursAgo);
        var captures = new[]
        {
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-60), 100.00m, 0.10m, 0m, 0m, 0m, false)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 90.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: true,
            ProviderAccountStatus: status,
            HasUnresolvedCriticalBalanceDrift: hasCriticalDrift,
            LastDailyReconciliationSyncedUntilUtc: syncedUntil,
            DailyReconciliationStalenessThreshold: TimeSpan.FromHours(48),
            RouteRisk: route,
            OverrideRisk: null,
            Captures: captures));

        Assert.False(result.IsError);
        var p = result.Value;
        Assert.True(p.IsAccountBlocked);
        Assert.Equal(expectedReason, p.AccountBlockReason);
        Assert.Equal(0m, p.SettleableBalance);
    }

    [Fact]
    public void SettlementPolicy_EffectiveRisk_StrengthensWithOverride_AndRejectsInvalidHoldOrder()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 7, ReserveRate: 0.10m, DisputeHoldDays: 30);
        var overrideRisk = new SettlementRiskOverride(ShortHoldDays: 14, ReserveRate: 0.30m, DisputeHoldDays: 60);

        var captures = new[]
        {
            // Day 10: would be Reserve under route (7d), but is ShortHold under override (14d)
            new SettlementCaptureSnapshot(Guid.NewGuid(), Now.AddDays(-10), 100.00m, 0.10m, 0m, 0m, 0m, false)
        };

        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 90.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: false, ProviderAccountStatus.Active, false, null,
            TimeSpan.FromHours(48), route, overrideRisk, captures));

        Assert.False(result.IsError);
        Assert.Equal((short)14, result.Value.EffectiveShortHoldDays);
        Assert.Equal(0.30m, result.Value.EffectiveReserveRate);
        Assert.Equal((short)60, result.Value.EffectiveDisputeHoldDays);
        Assert.Equal(90.00m, result.Value.ShortHoldAmount);
        Assert.Equal(0m, result.Value.SettleableBalance);

        var invalid = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: 90.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: false, ProviderAccountStatus.Active, false, null,
            TimeSpan.FromHours(48), route, new SettlementRiskOverride(ShortHoldDays: 45, null, null), captures));

        Assert.True(invalid.IsError);
        Assert.Equal("SettlementPolicy.InvalidHoldOrder", invalid.FirstError.Code);
    }

    [Fact]
    public void SettlementPolicy_FloorsSettleableBalanceAtZero_WhenLedgerBalanceIsNegative()
    {
        var route = new SettlementRiskParameters(ShortHoldDays: 0, ReserveRate: 0m, DisputeHoldDays: 0);
        var result = SettlementPolicy.Evaluate(new SettlementPolicyInput(
            "USD", Now, LedgerBalance: -25.00m, PendingRefundsPayable: 0m,
            RequiresDailyReconciliation: false, ProviderAccountStatus.Active, false, null,
            TimeSpan.FromHours(48), route, null, []));

        Assert.False(result.IsError);
        Assert.Equal(-25.00m, result.Value.LedgerBalance);
        Assert.Equal(0m, result.Value.SettleableBalance);
    }

    [Fact]
    public void Settlement_Create_EnforcesMakerCheckerAndSourceAccountProof()
    {
        var amount = Money.Create(50.00m, "USD").Value;
        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();

        var sameActor = Settlement.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            LedgerAccountRole.Bank, null, amount, maker, maker, Now, "EXT-1", "{\"iban\":\"DE00\"}", "EVID-1", null);
        Assert.True(sameActor.IsError);
        Assert.Equal(ErrorType.Forbidden, sameActor.FirstError.Type);

        var providerAssetMissingTx = Settlement.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            LedgerAccountRole.ProviderAsset, null, amount, maker, checker, Now, "EXT-1", "{\"wallet\":\"w1\"}", "EVID-1", null);
        Assert.True(providerAssetMissingTx.IsError);
        Assert.Equal("Settlement.ProviderTransactionRequired", providerAssetMissingTx.FirstError.Code);

        var bankWithTx = Settlement.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            LedgerAccountRole.Bank, Guid.NewGuid(), amount, maker, checker, Now, "EXT-1", "{\"iban\":\"DE00\"}", "EVID-1", null);
        Assert.True(bankWithTx.IsError);
        Assert.Equal("Settlement.ProviderTransactionForbidden", bankWithTx.FirstError.Code);

        var validBank = Settlement.Create(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            LedgerAccountRole.Bank, null, amount, maker, checker, Now, "EXT-1", "{\"iban\":\"DE00\"}", "EVID-1", "Wire sent");
        Assert.False(validBank.IsError);
        Assert.Null(validBank.Value.ProviderTransactionId);
    }
}
