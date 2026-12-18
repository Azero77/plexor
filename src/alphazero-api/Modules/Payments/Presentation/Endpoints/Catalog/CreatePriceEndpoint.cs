using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Catalog;

public sealed record CreatePriceRequest
{
    public Guid ProductId { get; init; }
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
}

public sealed record PriceResponse(
    Guid PriceId,
    Guid TenantId,
    Guid ProductId,
    decimal Amount,
    string Currency,
    bool IsActive,
    DateTime CreatedAt);

public sealed class CreatePriceEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<CreatePriceRequest, PriceResponse>
{
    public override void Configure()
    {
        Post("/payments/prices");
        this.AccessControl("payments:ManageCatalog", (_, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Payments - Catalog"));
    }

    public override async Task HandleAsync(CreatePriceRequest req, CancellationToken ct)
    {
        var tenant = PaymentsEndpointContext.ResolveTenantId(tenantProvider);
        if (tenant.IsError)
        {
            await this.SendErrorResponseAsync(tenant.Errors, ct);
            return;
        }

        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var normalizedCurrency = (req.Currency ?? string.Empty).Trim().ToUpperInvariant();
        var result = await module.Send(
            new CreatePrice(tenant.Value, req.ProductId, req.Amount, normalizedCurrency, actorId.Value), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var price = result.Value;
        await Send.ResponseAsync(new PriceResponse(
            price.PriceId,
            price.TenantId,
            price.ProductId,
            price.Amount,
            price.Currency,
            price.IsActive,
            price.CreatedAt), StatusCodes.Status201Created, ct);
    }
}
