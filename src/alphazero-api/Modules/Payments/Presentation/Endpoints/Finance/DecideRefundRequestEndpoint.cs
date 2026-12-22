using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record DecideRefundRequestHttpRequest
{
    public Guid RefundRequestId { get; init; }
    public bool Approve { get; init; }
    public decimal? Amount { get; init; }
    public string? ReasonCode { get; init; }
    public bool RevokeAccess { get; init; }
    public string? DecisionNotes { get; init; }
}

public sealed class DecideRefundRequestEndpointSummary : Summary<DecideRefundRequestEndpoint>
{
    public DecideRefundRequestEndpointSummary()
    {
        Summary = "Approve or reject a student refund request";
        Description = "Enforces maker/checker separation, reserves Q41 capacity under Purchase lock, and dispatches provider refund issuance when approved.";
        Response<DecideRefundRequestResult>(StatusCodes.Status200OK, "Decision committed and provider issuance dispatched (or rejected).");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Validation failed.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Actor identity missing.");
        Response<ProblemDetails>(StatusCodes.Status403Forbidden, "Missing payments:IssueRefund permission or maker == checker.");
        Response<ProblemDetails>(StatusCodes.Status404NotFound, "Refund request or Purchase not found.");
        Response<ProblemDetails>(StatusCodes.Status409Conflict, "Invalid state transition, blocking dispute/refund, or Q41 capacity exceeded.");
    }
}

public sealed class DecideRefundRequestEndpoint(PaymentsModule module)
    : Endpoint<DecideRefundRequestHttpRequest, DecideRefundRequestResult>
{
    public override void Configure()
    {
        Post("/payments/refund-requests/{RefundRequestId:guid}/decide");
        this.AccessControl("payments:IssueRefund", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Refunds"));
        Summary(new DecideRefundRequestEndpointSummary());
    }

    public override async Task HandleAsync(DecideRefundRequestHttpRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new DecideRefundRequest(
            req.RefundRequestId,
            req.Approve,
            actorId.Value,
            req.Amount,
            req.ReasonCode,
            req.RevokeAccess,
            req.DecisionNotes), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
