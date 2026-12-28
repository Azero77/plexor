using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record UpdateProviderAccountRequest
{
    public Guid Id { get; init; }
    public string? ExternalAccountId { get; init; }
    public string? CredentialSecretName { get; init; }
    public string? WebhookSecretName { get; init; }
}

public sealed class UpdateProviderAccountEndpoint(PaymentsModule module)
    : Endpoint<UpdateProviderAccountRequest, ProviderAccountDto>
{
    public override void Configure()
    {
        Patch("/payments/provider-accounts/{Id:guid}");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
        Summary(s =>
        {
            s.Summary = "Update provider account details";
            s.Description = "Rotates provider account secret reference names or updates external account ID. Accepts secret names only (never secret values) and writes an audit entry.";
        });
    }

    public override async Task HandleAsync(UpdateProviderAccountRequest req, CancellationToken ct)
    {
        var actorUserId = PaymentsEndpointContext.ResolveActorUserId(User) ?? Guid.Empty;

        var result = await module.Send(
            new UpdateProviderAccount(
                req.Id,
                req.ExternalAccountId,
                req.CredentialSecretName,
                req.WebhookSecretName,
                actorUserId),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
