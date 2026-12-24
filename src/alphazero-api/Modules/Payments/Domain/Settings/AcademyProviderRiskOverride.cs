using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Settings;

public sealed class AcademyProviderRiskOverride : Entity
{
    private AcademyProviderRiskOverride() { }

    private AcademyProviderRiskOverride(
        Guid id,
        Guid tenantId,
        Guid providerCurrencyRouteId,
        short? shortHoldDays,
        decimal? reserveRate,
        short? disputeHoldDays,
        Guid updatedByUserId,
        DateTime updatedAt)
        : base(id)
    {
        TenantId = tenantId;
        ProviderCurrencyRouteId = providerCurrencyRouteId;
        ShortHoldDays = shortHoldDays;
        ReserveRate = reserveRate;
        DisputeHoldDays = disputeHoldDays;
        UpdatedByUserId = updatedByUserId;
        UpdatedAt = updatedAt;
    }

    public Guid TenantId { get; private set; }
    public Guid ProviderCurrencyRouteId { get; private set; }
    public short? ShortHoldDays { get; private set; }
    public decimal? ReserveRate { get; private set; }
    public short? DisputeHoldDays { get; private set; }
    public Guid UpdatedByUserId { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    public short EffectiveShortHoldDays(ProviderCurrencyRoute route) => ShortHoldDays ?? route.ShortHoldDays;
    public decimal EffectiveReserveRate(ProviderCurrencyRoute route) => ReserveRate ?? route.ReserveRate;
    public short EffectiveDisputeHoldDays(ProviderCurrencyRoute route) => DisputeHoldDays ?? route.DisputeHoldDays;

    public static ErrorOr<AcademyProviderRiskOverride> Upsert(
        Guid id,
        Guid tenantId,
        ProviderCurrencyRoute route,
        short? shortHoldDays,
        decimal? reserveRate,
        short? disputeHoldDays,
        Guid updatedByUserId,
        DateTime now)
    {
        if (id == Guid.Empty || tenantId == Guid.Empty || route.Id == Guid.Empty || updatedByUserId == Guid.Empty)
            return Error.Validation("RiskOverride.Identity", "Override, tenant, route, and actor ids are required.");

        if (shortHoldDays is < 0 || disputeHoldDays is < 0 || reserveRate is < 0m or > 1m)
            return Error.Validation("RiskOverride.Range", "Risk override values are outside the supported range.");

        if ((shortHoldDays.HasValue && shortHoldDays.Value < route.ShortHoldDays)
            || (reserveRate.HasValue && reserveRate.Value < route.ReserveRate)
            || (disputeHoldDays.HasValue && disputeHoldDays.Value < route.DisputeHoldDays))
        {
            return Error.Validation("RiskOverride.WeakerThanDefault",
                "Academy risk overrides may only strengthen route defaults.");
        }

        var effectiveShortHoldDays = shortHoldDays ?? route.ShortHoldDays;
        var effectiveDisputeHoldDays = disputeHoldDays ?? route.DisputeHoldDays;
        if (effectiveDisputeHoldDays < effectiveShortHoldDays)
        {
            return Error.Validation("RiskOverride.HoldOrder",
                "Effective DisputeHoldDays must be greater than or equal to effective ShortHoldDays.");
        }

        return new AcademyProviderRiskOverride(
            id,
            tenantId,
            route.Id,
            shortHoldDays,
            reserveRate,
            disputeHoldDays,
            updatedByUserId,
            now);
    }

    public static AcademyProviderRiskOverride Reconstitute(
        Guid id,
        Guid tenantId,
        Guid providerCurrencyRouteId,
        short? shortHoldDays,
        decimal? reserveRate,
        short? disputeHoldDays,
        Guid updatedByUserId,
        DateTime updatedAt) =>
        new(id, tenantId, providerCurrencyRouteId, shortHoldDays, reserveRate, disputeHoldDays, updatedByUserId, updatedAt);
}
