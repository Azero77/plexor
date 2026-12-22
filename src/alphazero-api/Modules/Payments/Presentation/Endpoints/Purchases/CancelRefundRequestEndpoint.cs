using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record CancelRefundRequestRequest
{
    public Guid RefundRequestId { get; init; }
}

public sealed record CancelRefundRequestResponse(
    Guid RefundRequestId,
    Guid PurchaseId,
    string Status);

public sealed class CancelRefundRequestEndpointSummary : Summary<CancelRefundRequestEndpoint>
{
    public CancelRefundRequestEndpointSummary()
    {
        Summary = "Cancel a student's open refund request";
        Description = "Transitions a Requested RefundRequest owned by the authenticated student to Cancelled.";
        Response<CancelRefundRequestResponse>(StatusCodes.Status200OK, "Refund request cancelled.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Validation failed.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Authentication or tenant context missing.");
        Response<ProblemDetails>(StatusCodes.Status403Forbidden, "Refund request belongs to another student.");
        Response<ProblemDetails>(StatusCodes.Status404NotFound, "Refund request not found.");
        Response<ProblemDetails>(StatusCodes.Status409Conflict, "Refund request is no longer in Requested status.");
    }
}

public sealed class CancelRefundRequestEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<CancelRefundRequestRequest, CancelRefundRequestResponse>
{
    public override void Configure()
    {
        Post("/payments/refund-requests/{RefundRequestId:guid}/cancel");
        Description(d => d.WithTags("Payments - Purchases"));
        Summary(new CancelRefundRequestEndpointSummary());
    }

    public override async Task HandleAsync(CancelRefundRequestRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new CancelRefundRequest(tenantId, studentId, req.RefundRequestId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var r = result.Value;
        await Send.OkAsync(new CancelRefundRequestResponse(r.RefundRequestId, r.PurchaseId, r.Status), ct);
    }
}
