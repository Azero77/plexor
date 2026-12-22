using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using ErrorOr;
using FluentAssertions;
using Xunit;

namespace Payments.UnitTests.Domain;

public sealed class AcademyRiskOverrideTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ProviderCurrencyRoute_Create_rejects_dispute_hold_shorter_than_short_hold()
    {
        var result = ProviderCurrencyRoute.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "USD",
            "USD",
            PresentmentMode.Adaptive,
            isEnabled: true,
            shortHoldDays: 30,
            reserveRate: 0.15m,
            disputeHoldDays: 14,
            requiresDailyReconciliation: false,
            adapterSupportsRoute: true);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("ProviderCurrencyRoute.HoldOrder");
    }

    [Fact]
    public void ProviderCurrencyRoute_Create_allows_equal_hold_days()
    {
        var result = ProviderCurrencyRoute.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "USD",
            "USD",
            PresentmentMode.Exact,
            isEnabled: true,
            shortHoldDays: 0,
            reserveRate: 0m,
            disputeHoldDays: 0,
            requiresDailyReconciliation: true,
            adapterSupportsRoute: true);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public void ProviderCurrencyRoute_Reconstitute_does_not_reject_legacy_hold_order()
    {
        var route = ProviderCurrencyRoute.Reconstitute(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "USD",
            "USD",
            PresentmentMode.Adaptive,
            isEnabled: true,
            shortHoldDays: 30,
            reserveRate: 0.10m,
            disputeHoldDays: 14,
            requiresDailyReconciliation: false);

        route.ShortHoldDays.Should().Be(30);
        route.DisputeHoldDays.Should().Be(14);
    }

    [Fact]
    public void Upsert_accepts_sparse_stricter_values_and_computes_effective_policy()
    {
        var route = ProviderCurrencyRoute.Create(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "USD",
            "USD",
            PresentmentMode.Adaptive,
            isEnabled: true,
            shortHoldDays: 14,
            reserveRate: 0.10m,
            disputeHoldDays: 120,
            requiresDailyReconciliation: false,
            adapterSupportsRoute: true,
            ProviderName.Create("stripe").Value).Value;

        var result = AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(),
            Guid.NewGuid(),
            route,
            shortHoldDays: 30,
            reserveRate: null,
            disputeHoldDays: null,
            updatedByUserId: Guid.NewGuid(),
            now: Now);

        result.IsError.Should().BeFalse();
        result.Value.ShortHoldDays.Should().Be(30);
        result.Value.ReserveRate.Should().BeNull();
        result.Value.DisputeHoldDays.Should().BeNull();
        result.Value.EffectiveShortHoldDays(route).Should().Be(30);
        result.Value.EffectiveReserveRate(route).Should().Be(0.10m);
        result.Value.EffectiveDisputeHoldDays(route).Should().Be(120);
    }

    [Fact]
    public void Upsert_allows_all_null_sparse_override_to_inherit_route_defaults()
    {
        var route = ProviderCurrencyRoute.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive,
            isEnabled: true, shortHoldDays: 14, reserveRate: 0.10m, disputeHoldDays: 120,
            requiresDailyReconciliation: false);

        var result = AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.NewGuid(), route,
            shortHoldDays: null, reserveRate: null, disputeHoldDays: null,
            updatedByUserId: Guid.NewGuid(), now: Now);

        result.IsError.Should().BeFalse();
        result.Value.EffectiveShortHoldDays(route).Should().Be(14);
        result.Value.EffectiveReserveRate(route).Should().Be(0.10m);
        result.Value.EffectiveDisputeHoldDays(route).Should().Be(120);
    }

    [Theory]
    [InlineData((short)7, null, null, "RiskOverride.WeakerThanDefault")]
    [InlineData(null, 0.05, null, "RiskOverride.WeakerThanDefault")]
    [InlineData(null, null, (short)90, "RiskOverride.WeakerThanDefault")]
    [InlineData((short)130, null, null, "RiskOverride.HoldOrder")]
    [InlineData((short)150, null, (short)140, "RiskOverride.HoldOrder")]
    public void Upsert_rejects_weaker_or_inverted_hold_values(
        short? shortHoldDays,
        double? reserveRate,
        short? disputeHoldDays,
        string expectedErrorCode)
    {
        var route = ProviderCurrencyRoute.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive,
            isEnabled: true, shortHoldDays: 14, reserveRate: 0.10m, disputeHoldDays: 120,
            requiresDailyReconciliation: false);

        var result = AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.NewGuid(), route,
            shortHoldDays,
            reserveRate.HasValue ? (decimal)reserveRate.Value : null,
            disputeHoldDays,
            updatedByUserId: Guid.NewGuid(),
            now: Now);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be(expectedErrorCode);
    }

    [Fact]
    public void Upsert_rejects_out_of_range_and_empty_identities()
    {
        var route = ProviderCurrencyRoute.Reconstitute(
            Guid.NewGuid(), Guid.NewGuid(), "USD", "USD", PresentmentMode.Exact,
            isEnabled: true, shortHoldDays: 0, reserveRate: 0m, disputeHoldDays: 0,
            requiresDailyReconciliation: true);

        AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.Empty, route, null, null, null, Guid.NewGuid(), Now)
            .IsError.Should().BeTrue();

        AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.NewGuid(), route, -1, null, null, Guid.NewGuid(), Now)
            .IsError.Should().BeTrue();

        AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.NewGuid(), route, null, 1.5m, null, Guid.NewGuid(), Now)
            .IsError.Should().BeTrue();

        AcademyProviderRiskOverride.Upsert(
            Guid.NewGuid(), Guid.NewGuid(), route, null, null, null, Guid.Empty, Now)
            .IsError.Should().BeTrue();
    }
}
