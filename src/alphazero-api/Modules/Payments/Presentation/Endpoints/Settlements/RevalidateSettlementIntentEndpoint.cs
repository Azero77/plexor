using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settlements;

public sealed class RevalidateSettlementIntentEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<SettlementRevalidationDto>
{
    public override void Configure()
    {
        Post("/payments/settlements/review-cases/{caseId}/revalidate");
        this.AccessControl("payments:RecordSettlement", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settlements"));
        Summary(s =>
        {
            s.Summary = "Revalidate an approved settlement review case";
            s.Description = "Recomputes SettleableBalance and policy checks under payable account lock before out-of-band transfer execution.";
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var caseId = Route<Guid>("caseId");
        var result = await module.Send(new RevalidateSettlementIntent(caseId), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
