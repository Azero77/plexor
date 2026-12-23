using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Settings;

public sealed record UpsertAcademyProviderRiskOverrideRequest
{
    public Guid TenantId { get; init; }
    public Guid RouteId { get; init; }
    public short? ShortHoldDays { get; init; }
    public decimal? ReserveRate { get; init; }
    public short? DisputeHoldDays { get; init; }
}

public sealed class UpsertAcademyProviderRiskOverrideEndpoint(PaymentsModule module)
    : Endpoint<UpsertAcademyProviderRiskOverrideRequest, AcademyProviderRiskOverrideDto>
{
    public override void Configure()
    {
        Put("/payments/tenants/{TenantId:guid}/routes/{RouteId:guid}/risk-overrides");
        this.AccessControl("payments:ManageAcademySettings", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Settings"));
        Summary(s =>
        {
            s.Summary = "Upsert per-Academy provider risk overrides";
            s.Description = "Upserts sparse stricter-only risk overrides (ShortHoldDays, ReserveRate, DisputeHoldDays) for an Academy on a ProviderCurrencyRoute. Effective values cannot weaken route defaults.";
        });
    }

    public override async Task HandleAsync(UpsertAcademyProviderRiskOverrideRequest req, CancellationToken ct)
    {
        var actorId = PaymentsEndpointContext.ResolveActorUserId(User);
        if (actorId is null || actorId == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var result = await module.Send(new UpsertAcademyProviderRiskOverride(
            req.TenantId,
            req.RouteId,
            req.ShortHoldDays,
            req.ReserveRate,
            req.DisputeHoldDays,
            actorId.Value), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
