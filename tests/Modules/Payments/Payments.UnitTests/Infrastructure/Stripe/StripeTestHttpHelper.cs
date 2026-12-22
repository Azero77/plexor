using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Payments.UnitTests.Infrastructure.Stripe;

internal sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    : HttpMessageHandler
{
    public List<CapturedHttpRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
            headers[header.Key] = string.Join(",", header.Value);

        Requests.Add(new CapturedHttpRequest(
            request.Method,
            request.RequestUri?.PathAndQuery ?? string.Empty,
            body,
            headers));

        return responder(request, body);
    }

    public static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}

internal sealed record CapturedHttpRequest(
    HttpMethod Method,
    string PathAndQuery,
    string? Body,
    IReadOnlyDictionary<string, string> Headers);

internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

internal static class StripeTestSignatures
{
    public static string Sign(string payload, string secret, DateTime timestampUtc)
    {
        var unix = new DateTimeOffset(DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var signedPayload = $"{unix}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload));
        var hex = Convert.ToHexStringLower(hash);
        return $"t={unix},v1={hex}";
    }
}
