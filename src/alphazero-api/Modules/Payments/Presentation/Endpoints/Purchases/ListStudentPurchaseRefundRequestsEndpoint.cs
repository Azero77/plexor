using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record ListStudentPurchaseRefundRequestsRequest
{
    public Guid PurchaseId { get; init; }
}

public sealed class ListStudentPurchaseRefundRequestsEndpointSummary : Summary<ListStudentPurchaseRefundRequestsEndpoint>
{
    public ListStudentPurchaseRefundRequestsEndpointSummary()
    {
        Summary = "List refund requests for a student's purchase";
        Description = "Returns refund requests submitted by the authenticated student for a specific purchase.";
        Response<IReadOnlyList<RefundRequestItem>>(StatusCodes.Status200OK, "Purchase refund requests.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Validation failed.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Authentication or tenant context missing.");
    }
}

public sealed class ListStudentPurchaseRefundRequestsEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<ListStudentPurchaseRefundRequestsRequest, IReadOnlyList<RefundRequestItem>>
{
    public override void Configure()
    {
        Get("/payments/purchases/{PurchaseId:guid}/refund-requests");
        Description(d => d.WithTags("Payments - Purchases"));
        Summary(new ListStudentPurchaseRefundRequestsEndpointSummary());
    }

    public override async Task HandleAsync(ListStudentPurchaseRefundRequestsRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(
            new ListStudentPurchaseRefundRequests(tenantId, studentId, req.PurchaseId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
