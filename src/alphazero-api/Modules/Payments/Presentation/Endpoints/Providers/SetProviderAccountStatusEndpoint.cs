using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed record SetProviderAccountStatusRequest
{
    public Guid Id { get; init; }
    public string Status { get; init; } = string.Empty;
}

public sealed class SetProviderAccountStatusEndpoint(PaymentsModule module)
    : Endpoint<SetProviderAccountStatusRequest, ProviderAccountDto>
{
    public override void Configure()
    {
        Patch("/payments/provider-accounts/{Id:guid}/status");
        this.AccessControl("payments:ManageProviders", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Providers"));
    }

    public override async Task HandleAsync(SetProviderAccountStatusRequest req, CancellationToken ct)
    {
        var result = await module.Send(new SetProviderAccountStatus(req.Id, req.Status), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
