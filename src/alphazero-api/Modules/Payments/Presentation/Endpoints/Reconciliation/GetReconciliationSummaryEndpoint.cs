using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record GetReconciliationSummaryRequest
{
    [QueryParam] public Guid? ProviderAccountId { get; init; }
}

public sealed class GetReconciliationSummaryEndpoint(PaymentsModule module)
    : Endpoint<GetReconciliationSummaryRequest, ReconciliationSummaryDto>
{
    public override void Configure()
    {
        Get("/payments/reconciliation/summary");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
        Summary(s =>
        {
            s.Summary = "Get reconciliation dashboard summary";
            s.Description = "Returns last run status, age, and SyncedUntilUtc watermark per ReconciliationRunKind, plus open finding counts grouped by severity and kind.";
        });
    }

    public override async Task HandleAsync(GetReconciliationSummaryRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetReconciliationSummary(req.ProviderAccountId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
