using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlphaZero.Modules.Notifications;

/// <summary>
/// Outbound email sender backed by Resend HTTP API.
/// Sends EventId/CorrelationId as Resend's Idempotency-Key header for stateless retry safety.
/// Never logs EmailSettings:ResendApiKey or full email bodies.
/// </summary>
public sealed class ResendEmailSender(
    HttpClient httpClient,
    IOptions<EmailSettings> options,
    ILogger<ResendEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ResendApiKey))
        {
            throw new InvalidOperationException("EmailSettings:ResendApiKey is not configured.");
        }

        var from = string.IsNullOrWhiteSpace(message.FromName)
            ? settings.FromAddress
            : $"{message.FromName} <{settings.FromAddress}>";

        var payload = new
        {
            from,
            to = new[] { message.To },
            subject = message.Subject,
            html = message.HtmlBody,
            text = message.TextBody
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildEndpointUri(settings.BaseUrl));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ResendApiKey);
        request.Headers.Add("Idempotency-Key", message.IdempotencyKey.ToString());
        request.Content = JsonContent.Create(payload);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Resend email delivery failed with status {StatusCode} for idempotency key {IdempotencyKey}.",
                (int)response.StatusCode,
                message.IdempotencyKey);
            throw new HttpRequestException(
                $"Resend email delivery failed with status code {(int)response.StatusCode}.",
                inner: null,
                statusCode: response.StatusCode);
        }

        logger.LogInformation(
            "Resend email accepted with status {StatusCode} for idempotency key {IdempotencyKey}.",
            (int)response.StatusCode,
            message.IdempotencyKey);
    }

    private static Uri BuildEndpointUri(string baseUrl)
    {
        var normalized = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.resend.com"
            : baseUrl.TrimEnd('/');
        return new Uri($"{normalized}/emails");
    }
}
