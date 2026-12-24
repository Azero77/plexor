using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record ListRouteRiskOverridesRequest
{
    public Guid RouteId { get; init; }
}

public sealed class ListRouteRiskOverridesEndpoint(PaymentsModule module)
    : Endpoint<ListRouteRiskOverridesRequest, IReadOnlyList<AcademyProviderRiskOverrideDto>>
{
    public override void Configure()
    {
        Get("/payments/providers/routes/{RouteId:guid}/risk-overrides");
        this.AccessControl("payments:ManageAcademySettings", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
        Summary(s =>
        {
            s.Summary = "List risk overrides for a provider currency route";
            s.Description = "Returns configured per-Academy stricter-only risk overrides for the specified ProviderCurrencyRoute.";
        });
    }

    public override async Task HandleAsync(ListRouteRiskOverridesRequest req, CancellationToken ct)
    {
        var result = await module.Send(new ListRouteRiskOverrides(req.RouteId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
