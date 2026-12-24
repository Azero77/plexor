using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Settings;

public sealed record AcademyProviderRiskOverrideDto(
    Guid Id,
    Guid TenantId,
    Guid ProviderCurrencyRouteId,
    short? ShortHoldDays,
    decimal? ReserveRate,
    short? DisputeHoldDays,
    short EffectiveShortHoldDays,
    decimal EffectiveReserveRate,
    short EffectiveDisputeHoldDays,
    Guid UpdatedByUserId,
    DateTime UpdatedAt);

public interface IAcademyRiskOverrideRepository
{
    Task<ProviderCurrencyRoute?> GetRouteAsync(Guid routeId, CancellationToken cancellationToken);
    Task<AcademyProviderRiskOverride?> GetAsync(Guid tenantId, Guid routeId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AcademyProviderRiskOverride>> ListByRouteAsync(Guid routeId, CancellationToken cancellationToken);
    Task UpsertAsync(AcademyProviderRiskOverride riskOverride, CancellationToken cancellationToken);
}

public sealed record UpsertAcademyProviderRiskOverride(
    Guid TenantId,
    Guid RouteId,
    short? ShortHoldDays,
    decimal? ReserveRate,
    short? DisputeHoldDays,
    Guid ActorUserId) : ICommand<AcademyProviderRiskOverrideDto>, ITransactionalCommand;

public sealed class UpsertAcademyProviderRiskOverrideHandler(
    IAcademyRiskOverrideRepository repository,
    IClock clock)
    : IRequestHandler<UpsertAcademyProviderRiskOverride, ErrorOr<AcademyProviderRiskOverrideDto>>
{
    public async Task<ErrorOr<AcademyProviderRiskOverrideDto>> Handle(
        UpsertAcademyProviderRiskOverride request,
        CancellationToken cancellationToken)
    {
        var route = await repository.GetRouteAsync(request.RouteId, cancellationToken);
        if (route is null)
            return Error.NotFound("ProviderCurrencyRoute.NotFound", "Provider Currency Route was not found.");

        var existing = await repository.GetAsync(request.TenantId, request.RouteId, cancellationToken);
        var overrideId = existing?.Id ?? Guid.CreateVersion7();

        var result = AcademyProviderRiskOverride.Upsert(
            overrideId,
            request.TenantId,
            route,
            request.ShortHoldDays,
            request.ReserveRate,
            request.DisputeHoldDays,
            request.ActorUserId,
            clock.Now);
        if (result.IsError) return result.Errors;

        await repository.UpsertAsync(result.Value, cancellationToken);
        return result.Value.ToDto(route);
    }
}

public sealed record ListRouteRiskOverrides(Guid RouteId) : IQuery<IReadOnlyList<AcademyProviderRiskOverrideDto>>;

public sealed class ListRouteRiskOverridesHandler(IAcademyRiskOverrideRepository repository)
    : IRequestHandler<ListRouteRiskOverrides, ErrorOr<IReadOnlyList<AcademyProviderRiskOverrideDto>>>
{
    public async Task<ErrorOr<IReadOnlyList<AcademyProviderRiskOverrideDto>>> Handle(
        ListRouteRiskOverrides request,
        CancellationToken cancellationToken)
    {
        if (request.RouteId == Guid.Empty)
            return Error.Validation("ProviderCurrencyRoute.Identity", "Route id is required.");

        var route = await repository.GetRouteAsync(request.RouteId, cancellationToken);
        if (route is null)
            return Error.NotFound("ProviderCurrencyRoute.NotFound", "Provider Currency Route was not found.");

        var overrides = await repository.ListByRouteAsync(request.RouteId, cancellationToken);
        return overrides.Select(item => item.ToDto(route)).ToArray();
    }
}

internal static class AcademyRiskOverrideDtoMappers
{
    public static AcademyProviderRiskOverrideDto ToDto(
        this AcademyProviderRiskOverride item,
        ProviderCurrencyRoute route) => new(
        item.Id,
        item.TenantId,
        item.ProviderCurrencyRouteId,
        item.ShortHoldDays,
        item.ReserveRate,
        item.DisputeHoldDays,
        item.EffectiveShortHoldDays(route),
        item.EffectiveReserveRate(route),
        item.EffectiveDisputeHoldDays(route),
        item.UpdatedByUserId,
        item.UpdatedAt);
}
