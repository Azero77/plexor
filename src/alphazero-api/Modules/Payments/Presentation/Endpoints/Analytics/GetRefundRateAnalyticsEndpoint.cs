using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record GetRefundRateAnalyticsRequest
{
    [QueryParam] public Guid ProviderAccountId { get; init; }
    [QueryParam] public string SettlementCurrency { get; init; } = string.Empty;
    [QueryParam] public DateOnly FromDay { get; init; }
    [QueryParam] public DateOnly ToDay { get; init; }
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public Guid? ProductId { get; init; }
}

public sealed class GetRefundRateAnalyticsEndpoint(PaymentsModule module)
    : Endpoint<GetRefundRateAnalyticsRequest, RefundRateAnalyticsResponseDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/refund-rate");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Get cohort refund-rate analytics";
            s.Description = "Returns cohort refund-rate metrics partitioned by (ProviderAccountId, SettlementCurrency) with provider capability metadata, excluding unapplied returns.";
        });
    }

    public override async Task HandleAsync(GetRefundRateAnalyticsRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: false, ct);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new GetRefundRateAnalytics(
                scope.Value,
                req.ProviderAccountId,
                req.SettlementCurrency,
                req.FromDay,
                req.ToDay,
                req.ProductId),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
