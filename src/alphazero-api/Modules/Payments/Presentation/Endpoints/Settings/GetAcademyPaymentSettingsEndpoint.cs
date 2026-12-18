using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settings;

public sealed record GetAcademyPaymentSettingsRequest
{
    public Guid TenantId { get; init; }
}

public sealed class GetAcademyPaymentSettingsEndpoint(PaymentsModule module)
    : Endpoint<GetAcademyPaymentSettingsRequest, AcademyPaymentSettingsDto>
{
    public override void Configure()
    {
        Get("/payments/settings/{TenantId:guid}");
        this.AccessControl("payments:ManageAcademySettings", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settings"));
    }

    public override async Task HandleAsync(GetAcademyPaymentSettingsRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetAcademyPaymentSettings(req.TenantId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
