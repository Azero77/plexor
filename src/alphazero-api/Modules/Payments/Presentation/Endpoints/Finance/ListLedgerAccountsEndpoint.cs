using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ListLedgerAccountsRequest
{
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Currency { get; init; }
    [QueryParam] public string? Role { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 50;
}

public sealed class ListLedgerAccountsEndpoint(PaymentsModule module)
    : Endpoint<ListLedgerAccountsRequest, PagedResult<LedgerAccountDto>>
{
    public override void Configure()
    {
        Get("/payments/ledger-accounts");
        this.AccessControlAny([
            new PermissionRequirement("payments:RecordSettlement", ResourceArn.AppUrn),
            new PermissionRequirement("payments:AdjustLedger", ResourceArn.AppUrn),
            new PermissionRequirement("payments:OpenReview", ResourceArn.AppUrn)
        ]);
        Description(d => d.WithTags("Payments - Finance Review"));
        Summary(s =>
        {
            s.Summary = "List ledger accounts";
            s.Description = "Returns a paginated list of ledger accounts filtered by tenant, provider account, currency, and role.";
        });
    }

    public override async Task HandleAsync(ListLedgerAccountsRequest req, CancellationToken ct)
    {
        var result = await module.Send(
            new ListLedgerAccounts(
                req.TenantId,
                req.ProviderAccountId,
                req.Currency,
                req.Role,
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
