using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record GetRevenueAnalyticsRequest
{
    [QueryParam] public Guid ProviderAccountId { get; init; }
    [QueryParam] public string SettlementCurrency { get; init; } = string.Empty;
    [QueryParam] public DateOnly FromDay { get; init; }
    [QueryParam] public DateOnly ToDay { get; init; }
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public Guid? ProductId { get; init; }
}

public sealed class GetRevenueAnalyticsEndpoint(PaymentsModule module)
    : Endpoint<GetRevenueAnalyticsRequest, RevenueAnalyticsResponseDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/revenue");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Get revenue analytics summary";
            s.Description = "Returns daily, Academy, and product revenue strictly partitioned by (ProviderAccountId, SettlementCurrency).";
        });
    }

    public override async Task HandleAsync(GetRevenueAnalyticsRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: false, ct);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new GetRevenueAnalytics(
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
