using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record GetSettlementPositionAnalyticsRequest
{
    [QueryParam] public Guid TenantId { get; init; }
    [QueryParam] public Guid ProviderAccountId { get; init; }
    [QueryParam] public string SettlementCurrency { get; init; } = string.Empty;
}

public sealed class GetSettlementPositionAnalyticsEndpoint(PaymentsModule module)
    : Endpoint<GetSettlementPositionAnalyticsRequest, SettlementPositionAnalyticsDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/settlement-position");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Get live settlement position analytics";
            s.Description = "Returns live SettleableBalance breakdown including ledger balance, pending refunds, holds, rolling reserve, stale/uncovered blocks, and settled-to-date totals.";
        });
    }

    public override async Task HandleAsync(GetSettlementPositionAnalyticsRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: true, ct);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var effectiveTenantId = scope.Value ?? req.TenantId;
        var result = await module.Send(
            new GetSettlementPositionAnalytics(
                effectiveTenantId,
                req.ProviderAccountId,
                req.SettlementCurrency),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
