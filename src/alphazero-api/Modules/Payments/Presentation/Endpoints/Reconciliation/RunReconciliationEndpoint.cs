using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record RunReconciliationRequest
{
    public Guid? ProviderAccountId { get; init; }
    public string? Kind { get; init; }
}

public sealed class RunReconciliationEndpoint(PaymentsModule module)
    : Endpoint<RunReconciliationRequest, IReadOnlyList<ReconciliationRunDto>>
{
    public override void Configure()
    {
        Post("/payments/reconciliation/run");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
    }

    public override async Task HandleAsync(RunReconciliationRequest req, CancellationToken ct)
    {
        var actorUserId = PaymentsEndpointContext.ResolveActorUserId(User);
        var triggeredBy = actorUserId is { } id && id != Guid.Empty
            ? $"operator:{id:D}"
            : "operator";

        var result = await module.Send(new RunProviderReconciliation(req.ProviderAccountId, req.Kind, triggeredBy), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
