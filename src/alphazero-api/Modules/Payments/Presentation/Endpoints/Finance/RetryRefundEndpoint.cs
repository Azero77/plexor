using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record RetryRefundHttpRequest
{
    public Guid RefundId { get; init; }
}

public sealed class RetryRefundEndpointSummary : Summary<RetryRefundEndpoint>
{
    public RetryRefundEndpointSummary()
    {
        Summary = "Retry a pending refund against the payment provider";
        Description = "Re-dispatches a Pending Refund using its RefundId idempotency key.";
        Response<IssueRefundResult>(StatusCodes.Status200OK, "Refund call dispatched or already settled.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Validation failed.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Missing or invalid authentication credentials.");
        Response<ProblemDetails>(StatusCodes.Status403Forbidden, "Missing payments:IssueRefund permission.");
        Response<ProblemDetails>(StatusCodes.Status404NotFound, "Refund not found.");
        Response<ProblemDetails>(StatusCodes.Status409Conflict, "Refund already failed.");
    }
}

public sealed class RetryRefundEndpoint(PaymentsModule module)
    : Endpoint<RetryRefundHttpRequest, IssueRefundResult>
{
    public override void Configure()
    {
        Post("/payments/refunds/{RefundId:guid}/retry");
        this.AccessControl("payments:IssueRefund", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Refunds"));
        Summary(new RetryRefundEndpointSummary());
    }

    public override async Task HandleAsync(RetryRefundHttpRequest req, CancellationToken ct)
    {
        var result = await module.Send(new RetryRefund(req.RefundId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
