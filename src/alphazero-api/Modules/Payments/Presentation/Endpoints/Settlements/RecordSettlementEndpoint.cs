using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settlements;

public sealed record RecordSettlementRequest
{
    public Guid CaseId { get; init; }
    public Guid? ProviderTransactionId { get; init; }
    public string ExternalReference { get; init; } = string.Empty;
    public string EvidenceReference { get; init; } = string.Empty;
    public string? Notes { get; init; }
}

public sealed class RecordSettlementEndpoint(PaymentsModule module)
    : Endpoint<RecordSettlementRequest, SettlementDto>
{
    public override void Configure()
    {
        Post("/payments/settlements/review-cases/{caseId}/record");
        this.AccessControl("payments:RecordSettlement", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settlements"));
        Summary(s =>
        {
            s.Summary = "Record a confirmed settlement transfer";
            s.Description = "Records a confirmed out-of-band settlement transfer, posts Dr AcademyPayable / Cr SourceAccount, resolves the approved review case, and audits atomically. RecordedByUserId must match the maker (OpenedByUserId) and differ from ApprovedByUserId.";
        });
    }

    public override async Task HandleAsync(RecordSettlementRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new RecordSettlement(
            req.CaseId,
            actorId.Value,
            req.ProviderTransactionId,
            req.ExternalReference,
            req.EvidenceReference,
            req.Notes), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.ResponseAsync(result.Value, StatusCodes.Status201Created, ct);
    }
}
