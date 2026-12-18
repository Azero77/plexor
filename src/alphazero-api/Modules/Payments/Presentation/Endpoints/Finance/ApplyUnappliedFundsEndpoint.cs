using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ApplyUnappliedFundsRequest
{
    public Guid CaseId { get; init; }
    public string? Resolution { get; init; }
}

public sealed record ApplyUnappliedFundsResponse(
    Guid CaseId,
    Guid PurchaseId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed class ApplyUnappliedFundsEndpoint(PaymentsModule module)
    : Endpoint<ApplyUnappliedFundsRequest, ApplyUnappliedFundsResponse>
{
    public override void Configure()
    {
        Post("/payments/review-cases/{caseId}/resolve-apply");
        this.AccessControl("payments:ApproveReview", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(ApplyUnappliedFundsRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new ApplyUnappliedFunds(
            req.CaseId,
            actorId.Value,
            req.Resolution), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var r = result.Value;
        await Send.OkAsync(new ApplyUnappliedFundsResponse(r.CaseId, r.PurchaseId, r.LedgerEntryId, r.IsDuplicate), ct);
    }
}
