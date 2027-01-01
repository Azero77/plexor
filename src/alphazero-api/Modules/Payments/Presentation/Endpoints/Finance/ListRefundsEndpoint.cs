using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ListRefundsRequest
{
    [QueryParam] public Guid? TenantId { get; init; }
    [QueryParam] public Guid? PurchaseId { get; init; }
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Status { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListRefundsEndpoint(PaymentsModule module)
    : Endpoint<ListRefundsRequest, PagedResult<RefundSummaryDto>>
{
    public override void Configure()
    {
        Get("/payments/refunds");
        this.AccessControl("payments:IssueRefund", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Refunds"));
        Summary(s =>
        {
            s.Summary = "List platform refunds";
            s.Description = "Returns a paginated list of refunds filtered by tenant, purchase, provider account, and status.";
        });
    }

    public override async Task HandleAsync(ListRefundsRequest req, CancellationToken ct)
    {
        var result = await module.Send(
            new ListRefunds(
                req.TenantId,
                req.PurchaseId,
                req.ProviderAccountId,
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
