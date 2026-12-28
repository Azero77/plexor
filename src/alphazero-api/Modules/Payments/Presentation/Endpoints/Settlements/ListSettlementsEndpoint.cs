using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settlements;

public sealed record ListSettlementsRequest
{
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Currency { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListSettlementsEndpoint(PaymentsModule module)
    : Endpoint<ListSettlementsRequest, PagedResult<SettlementDto>>
{
    public override void Configure()
    {
        Get("/payments/settlements");
        Description(d => d.WithTags("Payments - Settlements"));
        Summary(s =>
        {
            s.Summary = "List historical settlements";
            s.Description = "Returns a paginated list of recorded settlements filtered by tenant, provider account, and currency.";
        });
    }

    public override async Task HandleAsync(ListSettlementsRequest req, CancellationToken ct)
    {
        var auth = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(
            HttpContext,
            User,
            [
                ("payments:RecordSettlement", ResourceArn.AppUrn),
                ("payments:ViewPlatformAnalytics", ResourceArn.AppUrn)
            ],
            ct);
        if (auth.IsError)
        {
            await this.SendErrorResponseAsync(auth.Errors, ct);
            return;
        }

        var result = await module.Send(
            new ListSettlements(
                req.TenantId,
                req.ProviderAccountId,
                req.Currency,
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
