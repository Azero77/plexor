using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ResolveManualCorrectionRequest
{
    public Guid CaseId { get; init; }
    public string? Resolution { get; init; }
}

public sealed record ResolveManualCorrectionResponse(
    Guid CaseId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed class ResolveManualCorrectionEndpoint(PaymentsModule module)
    : Endpoint<ResolveManualCorrectionRequest, ResolveManualCorrectionResponse>
{
    public override void Configure()
    {
        Post("/payments/reviews/{caseId:guid}/resolve-adjustment");
        this.AccessControl("payments:AdjustLedger", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
        Summary(s =>
        {
            s.Summary = "Resolve an approved manual correction case";
            s.Description = "Posts a balanced LedgerEntryType.ManualAdjustment using the approved ManualCorrection review case's immutable adjustment lines and marks the case resolved.";
        });
    }

    public override async Task HandleAsync(ResolveManualCorrectionRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new ResolveManualCorrection(
            req.CaseId,
            actorId.Value,
            req.Resolution), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var r = result.Value;
        await Send.OkAsync(
            new ResolveManualCorrectionResponse(r.CaseId, r.LedgerEntryId, r.IsDuplicate), ct);
    }
}
