using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ListUnappliedTransactionsRequest
{
    public Guid? TenantId { get; init; }
    public Guid? ProviderAccountId { get; init; }
    public bool OnlyWithRemainingBalance { get; init; } = true;
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

public sealed class ListUnappliedTransactionsEndpoint(PaymentsModule module)
    : Endpoint<ListUnappliedTransactionsRequest, UnappliedTransactionsPage>
{
    public override void Configure()
    {
        Get("/payments/unapplied-transactions");
        this.AccessControl(
            "payments:OpenReview",
            req => req.TenantId is { } t && t != Guid.Empty ? ResourceArn.ForTenant(t) : ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(ListUnappliedTransactionsRequest req, CancellationToken ct)
    {
        var scope = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(User, req.TenantId);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(new ListUnappliedTransactions(
            scope.Value,
            req.ProviderAccountId,
            req.OnlyWithRemainingBalance,
            req.Page,
            req.PageSize), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
