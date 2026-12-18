using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record ListReconciliationFindingsRequest
{
    [QueryParam] public Guid? RunId { get; init; }
    [QueryParam] public Guid? ProviderAccountId { get; init; }
    [QueryParam] public string? Severity { get; init; }
    [QueryParam] public bool? UnresolvedOnly { get; init; }
    [QueryParam] public int Page { get; init; } = 1;
    [QueryParam] public int PageSize { get; init; } = 25;
}

public sealed class ListReconciliationFindingsEndpoint(PaymentsModule module)
    : Endpoint<ListReconciliationFindingsRequest, ReconciliationFindingPage>
{
    public override void Configure()
    {
        Get("/payments/reconciliation/findings");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
    }

    public override async Task HandleAsync(ListReconciliationFindingsRequest req, CancellationToken ct)
    {
        var result = await module.Send(
            new ListReconciliationFindings(
                req.RunId,
                req.ProviderAccountId,
                req.Severity,
                req.UnresolvedOnly,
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
