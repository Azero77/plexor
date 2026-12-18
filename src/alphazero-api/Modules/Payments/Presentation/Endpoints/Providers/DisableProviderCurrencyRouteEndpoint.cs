using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record DisableProviderCurrencyRouteRequest
{
    public Guid Id { get; init; }
    public Guid RouteId { get; init; }
}

public sealed class DisableProviderCurrencyRouteEndpoint(PaymentsModule module)
    : Endpoint<DisableProviderCurrencyRouteRequest>
{
    public override void Configure()
    {
        Post("/payments/provider-accounts/{Id:guid}/routes/{RouteId:guid}/disable");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(DisableProviderCurrencyRouteRequest req, CancellationToken ct)
    {
        var result = await module.Send(new DisableProviderCurrencyRoute(req.Id, req.RouteId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
