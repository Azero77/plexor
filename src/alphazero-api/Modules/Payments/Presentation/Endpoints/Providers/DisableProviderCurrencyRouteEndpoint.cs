using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed class DisableProviderCurrencyRouteEndpoint(PaymentsModule module)
    : EndpointWithoutRequest
{
    public override void Configure()
    {
        Post("/payments/provider-accounts/{Id:guid}/routes/{RouteId:guid}/disable");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var providerAccountId = Route<Guid>("Id");
        var routeId = Route<Guid>("RouteId");
        var result = await module.Send(new DisableProviderCurrencyRoute(providerAccountId, routeId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
