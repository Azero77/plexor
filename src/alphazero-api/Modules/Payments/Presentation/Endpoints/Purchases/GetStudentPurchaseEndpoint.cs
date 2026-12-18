using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record GetStudentPurchaseRequest
{
    public Guid PurchaseId { get; init; }
}

public sealed class GetStudentPurchaseEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<GetStudentPurchaseRequest, PurchaseDetail>
{
    public override void Configure()
    {
        Get("/payments/purchases/{PurchaseId:guid}");
        Description(d => d.WithTags("Payments - Purchases"));
    }

    public override async Task HandleAsync(GetStudentPurchaseRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new GetStudentPurchase(tenantId, studentId, req.PurchaseId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
