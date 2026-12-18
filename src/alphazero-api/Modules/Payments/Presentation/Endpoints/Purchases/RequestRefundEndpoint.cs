using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record RequestRefundRequest
{
    public Guid PurchaseId { get; init; }
    public string? Reason { get; init; }
}

public sealed record RequestRefundResponse(
    Guid RefundRequestId,
    Guid PurchaseId,
    string Status);

public sealed class RequestRefundEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<RequestRefundRequest, RequestRefundResponse>
{
    public override void Configure()
    {
        Post("/payments/purchases/{PurchaseId:guid}/refund-requests");
        Description(d => d.WithTags("Payments - Purchases"));
    }

    public override async Task HandleAsync(RequestRefundRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new RequestRefund(tenantId, studentId, req.PurchaseId, req.Reason), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var r = result.Value;
        await Send.OkAsync(new RequestRefundResponse(r.RefundRequestId, r.PurchaseId, r.Status), ct);
    }
}
