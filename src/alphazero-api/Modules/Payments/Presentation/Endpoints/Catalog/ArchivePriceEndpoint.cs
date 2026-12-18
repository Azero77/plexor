using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Catalog;

public sealed record ArchivePriceRequest
{
    public Guid PriceId { get; init; }
}

public sealed class ArchivePriceEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<ArchivePriceRequest>
{
    public override void Configure()
    {
        Post("/payments/prices/{PriceId:guid}/archive");
        this.AccessControl("payments:ManageCatalog", (_, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Payments - Catalog"));
    }

    public override async Task HandleAsync(ArchivePriceRequest req, CancellationToken ct)
    {
        var tenant = PaymentsEndpointContext.ResolveTenantId(tenantProvider);
        if (tenant.IsError)
        {
            await this.SendErrorResponseAsync(tenant.Errors, ct);
            return;
        }

        var result = await module.Send(new ArchivePrice(tenant.Value, req.PriceId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
