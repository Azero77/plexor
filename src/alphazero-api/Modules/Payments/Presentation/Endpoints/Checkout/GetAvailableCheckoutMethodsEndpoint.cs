using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Checkout;

public sealed record GetAvailableCheckoutMethodsRequest
{
    public Guid ProductId { get; init; }
    public Guid PriceId { get; init; }
}

public sealed record PaymentMethodResponse(
    Guid ProviderCurrencyRouteId,
    string ProviderName,
    string IntegrationCurrency,
    string SettlementCurrency,
    string PresentmentMode);

public sealed record AvailableCheckoutMethodsResponse(
    IReadOnlyList<PaymentMethodResponse> Methods,
    bool HasActiveEnrollment);

public sealed class GetAvailableCheckoutMethodsEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<GetAvailableCheckoutMethodsRequest, AvailableCheckoutMethodsResponse>
{
    public override void Configure()
    {
        Get("/payments/checkout/methods");
        Description(d => d.WithTags("Payments - Checkout"));
    }

    public override async Task HandleAsync(GetAvailableCheckoutMethodsRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(
            new GetAvailableCheckoutMethods(tenantId, studentId, req.ProductId, req.PriceId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var methods = result.Value.Methods
            .Select(method => new PaymentMethodResponse(
                method.ProviderCurrencyRouteId,
                method.ProviderName,
                method.IntegrationCurrency,
                method.SettlementCurrency,
                method.PresentmentMode))
            .ToArray();

        await Send.OkAsync(new AvailableCheckoutMethodsResponse(methods, result.Value.HasActiveEntitlement), ct);
    }
}
