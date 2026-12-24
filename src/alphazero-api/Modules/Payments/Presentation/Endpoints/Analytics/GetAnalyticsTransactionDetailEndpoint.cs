using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record GetAnalyticsTransactionDetailRequest
{
    public Guid PurchaseId { get; init; }
    [QueryParam] public Guid? TenantId { get; init; }
}

public sealed class GetAnalyticsTransactionDetailEndpoint(PaymentsModule module)
    : Endpoint<GetAnalyticsTransactionDetailRequest, AnalyticsTransactionDetailDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/transactions/{PurchaseId:guid}");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Get analytics transaction drill-down";
            s.Description = "Returns transaction details joining ProviderTransaction, LedgerEntries, WebhookEvents metadata, Refunds, Disputes, and PaymentsAuditLogs.";
        });
    }

    public override async Task HandleAsync(GetAnalyticsTransactionDetailRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: true, ct);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new GetAnalyticsTransactionDetail(req.PurchaseId, scope.Value),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
