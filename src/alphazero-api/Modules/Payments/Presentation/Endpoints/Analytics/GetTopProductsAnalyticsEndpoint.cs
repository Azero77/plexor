using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record GetTopProductsAnalyticsRequest
{
    [QueryParam] public Guid ProviderAccountId { get; init; }
    [QueryParam] public string SettlementCurrency { get; init; } = string.Empty;
    [QueryParam] public DateOnly FromDay { get; init; }
    [QueryParam] public DateOnly ToDay { get; init; }
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public int Limit { get; init; } = 10;
}

public sealed class GetTopProductsAnalyticsEndpoint(PaymentsModule module)
    : Endpoint<GetTopProductsAnalyticsRequest, TopProductsAnalyticsResponseDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/top-products");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Get top-selling products analytics";
            s.Description = "Returns top-selling products ranked strictly within a single (ProviderAccountId, SettlementCurrency) partition.";
        });
    }

    public override async Task HandleAsync(GetTopProductsAnalyticsRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: false, ct);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new GetTopProductsAnalytics(
                scope.Value,
                req.ProviderAccountId,
                req.SettlementCurrency,
                req.FromDay,
                req.ToDay,
                req.Limit),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
