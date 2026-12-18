using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Webhooks;

public sealed record WebhookIngestResponse(Guid EventId, bool IsNew);

internal static class ShamCashWebhookEndpointHelper
{
    public static async Task HandleAsync(
        IEndpoint endpoint,
        PaymentsModule module,
        string callbackEventType,
        CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await endpoint.HttpContext.Request.Body.CopyToAsync(buffer, ct);
        var rawBody = buffer.ToArray();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in endpoint.HttpContext.Request.Headers)
            headers[header.Key] = header.Value.ToString();

        var result = await module.Send(
            new ReceiveProviderWebhook("sham-cash", headers, rawBody, callbackEventType),
            ct);

        if (result.IsError)
        {
            await endpoint.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await endpoint.HttpContext.Response.SendAsync(
            new WebhookIngestResponse(result.Value.EventId, result.Value.IsNew),
            StatusCodes.Status200OK,
            cancellation: ct);
    }
}
