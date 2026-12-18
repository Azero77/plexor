using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record DecidePaymentReviewRequest
{
    public Guid CaseId { get; init; }
    public bool Approve { get; init; }
    public string? Notes { get; init; }
}

public sealed class DecidePaymentReviewEndpoint(PaymentsModule module)
    : Endpoint<DecidePaymentReviewRequest, PaymentReviewCaseDto>
{
    public override void Configure()
    {
        Post("/payments/review-cases/{caseId}/decide");
        this.AccessControl("payments:ApproveReview", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(DecidePaymentReviewRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new DecidePaymentReview(
            req.CaseId,
            req.Approve,
            actorId.Value,
            req.Notes), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
