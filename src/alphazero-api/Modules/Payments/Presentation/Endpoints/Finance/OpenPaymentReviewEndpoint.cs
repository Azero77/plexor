using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record OpenPaymentReviewRequest
{
    public Guid? TenantId { get; init; }
    public string Type { get; init; } = string.Empty;
    public Guid ProviderAccountId { get; init; }
    public Guid? ProviderTransactionId { get; init; }
    public Guid? CheckoutSessionId { get; init; }
    public Guid? TargetUserId { get; init; }
    public Guid? TargetProductId { get; init; }
    public Guid? TargetPriceId { get; init; }
    public Guid? TargetProviderCurrencyRouteId { get; init; }
    public Guid? PurchaseId { get; init; }
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string? ReasonCode { get; init; }
    public bool? RevokeAccess { get; init; }
    public string? ProviderSupportReference { get; init; }
    public string EvidenceReference { get; init; } = string.Empty;
    public IReadOnlyList<ManualAdjustmentLineInput>? AdjustmentLines { get; init; }
}

public sealed class OpenPaymentReviewEndpoint(PaymentsModule module)
    : Endpoint<OpenPaymentReviewRequest, PaymentReviewCaseDto>
{
    public override void Configure()
    {
        Post("/payments/review-cases");
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(OpenPaymentReviewRequest req, CancellationToken ct)
    {
        var openReviewResource = req.TenantId is { } t && t != Guid.Empty
            ? ResourceArn.ForTenant(t)
            : ResourceArn.AppUrn;
        var requirements = new List<(string Permission, ResourceArn Resource)>
        {
            ("payments:OpenReview", openReviewResource)
        };
        if (string.Equals(req.Type?.Trim(), "ManualCorrection", StringComparison.OrdinalIgnoreCase))
            requirements.Add(("payments:AdjustLedger", ResourceArn.AppUrn));

        var auth = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(HttpContext, User, requirements, ct);
        if (auth.IsError)
        {
            await this.SendErrorResponseAsync(auth.Errors, ct);
            return;
        }

        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var scope = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(User, req.TenantId);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var normalizedCurrency = (req.Currency ?? string.Empty).Trim().ToUpperInvariant();
        var result = await module.Send(new OpenPaymentReview(
            scope.Value,
            req.Type ?? string.Empty,
            req.ProviderAccountId,
            req.ProviderTransactionId,
            req.CheckoutSessionId,
            req.TargetUserId,
            req.TargetProductId,
            req.TargetPriceId,
            req.TargetProviderCurrencyRouteId,
            req.PurchaseId,
            req.Amount,
            normalizedCurrency,
            req.ReasonCode,
            req.RevokeAccess,
            actorId.Value,
            req.ProviderSupportReference,
            req.EvidenceReference,
            req.AdjustmentLines), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.ResponseAsync(result.Value, StatusCodes.Status201Created, ct);
    }
}
