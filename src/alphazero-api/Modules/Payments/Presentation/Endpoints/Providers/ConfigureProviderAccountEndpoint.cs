using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record ConfigureProviderAccountRequest
{
    public Guid? Id { get; init; }
    public string ProviderName { get; init; } = string.Empty;
    public string Environment { get; init; } = string.Empty;
    public string ExternalAccountId { get; init; } = string.Empty;
    public string Status { get; init; } = "Active";
    public string CredentialSecretName { get; init; } = string.Empty;
    public string WebhookSecretName { get; init; } = string.Empty;
}

public sealed class ConfigureProviderAccountEndpoint(PaymentsModule module)
    : Endpoint<ConfigureProviderAccountRequest, ProviderAccountDto>
{
    public override void Configure()
    {
        Post("/payments/provider-accounts");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(ConfigureProviderAccountRequest req, CancellationToken ct)
    {
        var id = req.Id is { } provided && provided != Guid.Empty ? provided : Guid.CreateVersion7();
        var result = await module.Send(new ConfigureProviderAccount(
            id,
            req.ProviderName,
            req.Environment,
            req.ExternalAccountId,
            req.Status,
            req.CredentialSecretName,
            req.WebhookSecretName), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.ResponseAsync(result.Value, StatusCodes.Status201Created, ct);
    }
}
