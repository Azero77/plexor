using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record ListStudentPurchasesRequest
{
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

public sealed class ListStudentPurchasesEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<ListStudentPurchasesRequest, PurchasePage>
{
    public override void Configure()
    {
        Get("/payments/purchases");
        Description(d => d.WithTags("Payments - Purchases"));
    }

    public override async Task HandleAsync(ListStudentPurchasesRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new ListStudentPurchases(tenantId, studentId, req.Page, req.PageSize), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
