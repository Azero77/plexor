using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settings;

public sealed record UpdateAcademyPaymentSettingsRequest
{
    public Guid TenantId { get; init; }
    public bool OnlineSellingEnabled { get; init; }
    public decimal CommissionShare { get; init; }
    public short? RefundWindowDays { get; init; }
}

public sealed class UpdateAcademyPaymentSettingsEndpoint(PaymentsModule module)
    : Endpoint<UpdateAcademyPaymentSettingsRequest, AcademyPaymentSettingsDto>
{
    public override void Configure()
    {
        Put("/payments/settings/{TenantId:guid}");
        this.AccessControl("payments:ManageAcademySettings", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settings"));
    }

    public override async Task HandleAsync(UpdateAcademyPaymentSettingsRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new UpdateAcademyPaymentSettings(
            req.TenantId,
            req.OnlineSellingEnabled,
            req.CommissionShare,
            req.RefundWindowDays,
            actorId.Value), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
