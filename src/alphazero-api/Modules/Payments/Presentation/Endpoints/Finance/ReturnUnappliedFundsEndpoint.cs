using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ReturnUnappliedFundsRequest
{
    public Guid CaseId { get; init; }
    public string ExternalTransactionId { get; init; } = string.Empty;
    public DateTime OccurredAt { get; init; }
    public string EvidenceReference { get; init; } = string.Empty;
    public string? Resolution { get; init; }
}

public sealed record ReturnUnappliedFundsResponse(
    Guid CaseId,
    Guid OutgoingProviderTransactionId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed class ReturnUnappliedFundsEndpoint(PaymentsModule module)
    : Endpoint<ReturnUnappliedFundsRequest, ReturnUnappliedFundsResponse>
{
    public override void Configure()
    {
        Post("/payments/review-cases/{caseId}/resolve-return");
        this.AccessControl("payments:ApproveReview", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(ReturnUnappliedFundsRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new ReturnUnappliedFunds(
            req.CaseId,
            req.ExternalTransactionId,
            req.OccurredAt,
            req.EvidenceReference,
            actorId.Value,
            req.Resolution), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var r = result.Value;
        await Send.OkAsync(
            new ReturnUnappliedFundsResponse(r.CaseId, r.OutgoingProviderTransactionId, r.LedgerEntryId, r.IsDuplicate), ct);
    }
}
