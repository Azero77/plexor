using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settlements;

public sealed record OpenSettlementReviewRequest
{
    public Guid TenantId { get; init; }
    public Guid ProviderAccountId { get; init; }
    public Guid PayableAccountId { get; init; }
    public Guid SourceAccountId { get; init; }
    public string DestinationSnapshot { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string? ProviderSupportReference { get; init; }
    public string EvidenceReference { get; init; } = string.Empty;
}

public sealed class OpenSettlementReviewEndpoint(PaymentsModule module)
    : Endpoint<OpenSettlementReviewRequest, PaymentReviewCaseDto>
{
    public override void Configure()
    {
        Post("/payments/settlements/review-cases");
        this.AccessControl("payments:RecordSettlement", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settlements"));
        Summary(s =>
        {
            s.Summary = "Open a settlement review case (Maker)";
            s.Description = "Opens a PaymentReviewCase of type Settlement for the specified AcademyPayable and source account. Enforces at most one in-flight settlement case per payable.";
        });
    }

    public override async Task HandleAsync(OpenSettlementReviewRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new OpenSettlementReview(
            req.TenantId,
            req.ProviderAccountId,
            req.PayableAccountId,
            req.SourceAccountId,
            req.DestinationSnapshot,
            req.Amount,
            (req.Currency ?? string.Empty).Trim().ToUpperInvariant(),
            actorId.Value,
            req.ProviderSupportReference,
            req.EvidenceReference), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.ResponseAsync(result.Value, StatusCodes.Status201Created, ct);
    }
}
