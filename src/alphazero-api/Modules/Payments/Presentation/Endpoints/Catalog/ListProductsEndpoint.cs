using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Catalog;

public sealed record ListProductsRequest
{
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

public sealed class ListProductsEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<ListProductsRequest, ProductCatalogPage>
{
    public override void Configure()
    {
        Get("/payments/products");
        this.AccessControl("payments:ManageCatalog", (_, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Payments - Catalog"));
    }

    public override async Task HandleAsync(ListProductsRequest req, CancellationToken ct)
    {
        var tenant = PaymentsEndpointContext.ResolveTenantId(tenantProvider);
        if (tenant.IsError)
        {
            await this.SendErrorResponseAsync(tenant.Errors, ct);
            return;
        }

        var result = await module.Send(new ListTenantProducts(tenant.Value, req.Page, req.PageSize), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
