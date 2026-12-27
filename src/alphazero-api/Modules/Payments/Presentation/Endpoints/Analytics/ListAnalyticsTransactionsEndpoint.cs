using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record ListAnalyticsTransactionsRequest
{
    [QueryParam] public Guid ProviderAccountId { get; init; }
    [QueryParam] public string SettlementCurrency { get; init; } = string.Empty;
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public DateOnly? FromDay { get; init; }
    [QueryParam] public DateOnly? ToDay { get; init; }
    [QueryParam] public string? Status { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListAnalyticsTransactionsEndpoint(PaymentsModule module)
    : Endpoint<ListAnalyticsTransactionsRequest, AnalyticsTransactionsResponseDto>
{
    public override void Configure()
    {
        Get("/payments/analytics/transactions");
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "List analytics transactions";
            s.Description = "Returns a paginated list of transactions strictly partitioned by (ProviderAccountId, SettlementCurrency).";
        });
    }

    public override async Task HandleAsync(ListAnalyticsTransactionsRequest req, CancellationToken ct)
    {
        var scope = await AnalyticsEndpointAuth.AuthorizeAndResolveTenantScopeAsync(
            HttpContext, User, req.TenantId, allowImplicitTenantClaim: false, ct, allowIssueRefund: true);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new ListAnalyticsTransactions(
                scope.Value,
                req.ProviderAccountId,
                req.SettlementCurrency,
                req.FromDay,
                req.ToDay,
                req.Status,
                req.Page,
                req.PageSize),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
