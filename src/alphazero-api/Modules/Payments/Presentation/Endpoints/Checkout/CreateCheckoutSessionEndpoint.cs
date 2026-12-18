using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Checkout;

public sealed record CreateCheckoutSessionRequest
{
    public Guid ProductId { get; init; }
    public Guid PriceId { get; init; }
    public Guid ProviderCurrencyRouteId { get; init; }
}

public sealed record CheckoutMetadataResponse(
    string? PaymentNote,
    string? ReceiverAddress,
    string? ReceiverName);

public sealed record CreateCheckoutSessionResponse(
    Guid SessionId,
    Guid TenantId,
    Guid UserId,
    Guid ProductId,
    Guid PriceId,
    Guid ProviderCurrencyRouteId,
    string Status,
    string? ExternalCheckoutId,
    DateTime CreatedAt,
    string HostedUrl,
    DateTime? ExpiresAt,
    CheckoutMetadataResponse Metadata);

public sealed class CreateCheckoutSessionEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<CreateCheckoutSessionRequest, CreateCheckoutSessionResponse>
{
    public override void Configure()
    {
        Post("/payments/checkout/sessions");
        Description(d => d.WithTags("Payments - Checkout"));
    }

    public override async Task HandleAsync(CreateCheckoutSessionRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new CreateCheckoutSession(
            tenantId,
            studentId,
            req.ProductId,
            req.PriceId,
            req.ProviderCurrencyRouteId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var session = result.Value.Session;
        var hosted = result.Value.Hosted;
        await Send.OkAsync(new CreateCheckoutSessionResponse(
            session.Id,
            session.TenantId,
            session.UserId,
            session.ProductId,
            session.PriceId,
            session.ProviderCurrencyRouteId,
            session.Status,
            session.ExternalCheckoutId,
            session.CreatedAt,
            hosted.HostedUrl,
            hosted.ExpiresAt,
            new CheckoutMetadataResponse(
                hosted.Metadata.PaymentNote,
                hosted.Metadata.ReceiverAddress,
                hosted.Metadata.ReceiverName)), ct);
    }
}
