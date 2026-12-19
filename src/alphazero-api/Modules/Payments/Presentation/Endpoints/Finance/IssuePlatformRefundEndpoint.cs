using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record IssuePlatformRefundHttpRequest
{
    public Guid PurchaseId { get; init; }
    public decimal? Amount { get; init; }
    public string? ReasonCode { get; init; }
    public bool RevokeAccess { get; init; }
    public string? Reason { get; init; }
}

public sealed class IssuePlatformRefundEndpointSummary : Summary<IssuePlatformRefundEndpoint>
{
    public IssuePlatformRefundEndpointSummary()
    {
        Summary = "Issue a direct platform refund for a purchase";
        Description = "Reserves Q41 capacity under Purchase lock and dispatches the refund call to the provider.";
        Response<IssueRefundResult>(StatusCodes.Status200OK, "Platform refund reserved and provider call dispatched.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Validation failed.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Actor identity missing.");
        Response<ProblemDetails>(StatusCodes.Status403Forbidden, "Missing payments:IssueRefund permission.");
        Response<ProblemDetails>(StatusCodes.Status404NotFound, "Purchase not found.");
        Response<ProblemDetails>(StatusCodes.Status409Conflict, "Open RefundRequest, open Dispute, pending Refund, unsupported provider, or Q41 capacity exceeded.");
    }
}

public sealed class IssuePlatformRefundEndpoint(PaymentsModule module)
    : Endpoint<IssuePlatformRefundHttpRequest, IssueRefundResult>
{
    public override void Configure()
    {
        Post("/payments/purchases/{PurchaseId:guid}/refunds");
        this.AccessControl("payments:IssueRefund", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Refunds"));
        Summary(new IssuePlatformRefundEndpointSummary());
    }

    public override async Task HandleAsync(IssuePlatformRefundHttpRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new IssuePlatformRefund(
            req.PurchaseId,
            actorId.Value,
            req.Amount,
            req.ReasonCode,
            req.RevokeAccess,
            req.Reason), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
