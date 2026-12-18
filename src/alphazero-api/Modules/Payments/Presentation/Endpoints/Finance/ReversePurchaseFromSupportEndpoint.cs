using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ReversePurchaseFromSupportRequest
{
    public Guid CaseId { get; init; }
    public string ExternalTransactionId { get; init; } = string.Empty;
    public DateTime OccurredAt { get; init; }
    public string EvidenceReference { get; init; } = string.Empty;
    public string? Resolution { get; init; }
}

public sealed record ReversePurchaseFromSupportResponse(
    Guid CaseId,
    Guid RefundId,
    Guid PurchaseId,
    Guid OutgoingProviderTransactionId,
    Guid LedgerEntryId,
    string PurchaseStatus,
    bool AccessRevocationRequested,
    bool IsDuplicate);

public sealed class ReversePurchaseFromSupportEndpoint(PaymentsModule module)
    : Endpoint<ReversePurchaseFromSupportRequest, ReversePurchaseFromSupportResponse>
{
    public override void Configure()
    {
        Post("/payments/review-cases/{CaseId:guid}/resolve-reversal");
        this.AccessControl("payments:ApproveReview", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(ReversePurchaseFromSupportRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new ReversePurchaseFromSupport(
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
        await Send.OkAsync(new ReversePurchaseFromSupportResponse(
            r.CaseId,
            r.RefundId,
            r.PurchaseId,
            r.OutgoingProviderTransactionId,
            r.LedgerEntryId,
            r.PurchaseStatus,
            r.AccessRevocationRequested,
            r.IsDuplicate), ct);
    }
}
