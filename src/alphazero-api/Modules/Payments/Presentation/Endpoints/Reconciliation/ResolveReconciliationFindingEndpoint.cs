using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Reconciliation;

public sealed record ResolveReconciliationFindingRequest
{
    public Guid FindingId { get; init; }
}

public sealed class ResolveReconciliationFindingEndpoint(PaymentsModule module)
    : Endpoint<ResolveReconciliationFindingRequest, ReconciliationFindingDto>
{
    public override void Configure()
    {
        Post("/payments/reconciliation/findings/{FindingId:guid}/resolve");
        this.AccessControl("payments:RunReconciliation", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Reconciliation"));
    }

    public override async Task HandleAsync(ResolveReconciliationFindingRequest req, CancellationToken ct)
    {
        var actorUserId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorUserId is null || actorUserId == Guid.Empty)
        {
            await this.SendErrorResponseAsync(
                [Error.Unauthorized("Auth.Unauthorized", "Authenticated operator identity is required.")], ct);
            return;
        }

        var result = await module.Send(new ResolveReconciliationFinding(req.FindingId, actorUserId.Value), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
