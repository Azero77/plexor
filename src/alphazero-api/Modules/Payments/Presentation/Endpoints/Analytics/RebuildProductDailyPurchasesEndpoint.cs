using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Analytics;

public sealed record RebuildProductDailyPurchasesRequest
{
    public Guid? TenantId { get; init; }
    public Guid? ProviderAccountId { get; init; }
    public DateOnly? Day { get; init; }
    public DateOnly? FromDay { get; init; }
    public DateOnly? ToDay { get; init; }
}

public sealed class RebuildProductDailyPurchasesEndpoint(PaymentsModule module)
    : Endpoint<RebuildProductDailyPurchasesRequest, RebuildProductDailyPurchasesResult>
{
    public override void Configure()
    {
        Post("/payments/analytics/rebuild");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Analytics"));
        Summary(s =>
        {
            s.Summary = "Rebuild ProductDailyPurchases analytics projections";
            s.Description = "Triggers an on-demand rebuild of ProductDailyPurchases for a UTC-day range, optionally scoped by TenantId and ProviderAccountId.";
        });
    }

    public override async Task HandleAsync(RebuildProductDailyPurchasesRequest req, CancellationToken ct)
    {
        var result = await module.Send(
            new RebuildProductDailyPurchases(
                req.TenantId,
                req.ProviderAccountId,
                req.Day,
                req.FromDay,
                req.ToDay),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
