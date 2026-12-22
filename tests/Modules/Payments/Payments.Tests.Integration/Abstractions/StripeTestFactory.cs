using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using AlphaZero.Modules.Payments.IntegrationEvents;
using ErrorOr;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Payments.Tests.Integration.Abstractions;

public class StripePaymentsApiFactory : PaymentsApiFactory
{
    public const string StripeTestApiKeySecretName = "stripe/test/api-key";
    public const string StripeTestWebhookSecretName = "stripe/test/webhook-secret";
    public const string StripeLiveApiKeySecretName = "stripe/live/api-key";
    public const string StripeLiveWebhookSecretName = "stripe/live/webhook-secret";

    public const string StripeTestWebhookSecretValue = "whsec_test_integration_secret_1234";
    public const string StripeLiveWebhookSecretValue = "whsec_live_integration_secret_5678";

    public StripeTestHttpHandler StripeHttp { get; } = new();
    public ConcurrentBag<PurchaseActivatedIntegrationEvent> PublishedActivations { get; } = [];
    public ConcurrentBag<PurchaseAccessRevocationRequestedIntegrationEvent> PublishedRevocations { get; } = [];
    public ConcurrentBag<string> ConsumeEvents { get; } = [];
    private bool _observerAttached;

    protected override bool OwnsDatabase => false;

    public void UseSharedDatabase(PaymentsApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    public RotatableStripeSecretResolver Secrets { get; } = new(new Dictionary<string, string>
    {
        [StripeTestApiKeySecretName] = "sk_test_integration_key",
        [StripeTestWebhookSecretName] = StripeTestWebhookSecretValue,
        [StripeLiveApiKeySecretName] = "sk_live_integration_key",
        [StripeLiveWebhookSecretName] = StripeLiveWebhookSecretValue
    });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Payments:Stripe:MaxNetworkRetries", "0");
        builder.UseSetting("Payments:Stripe:WebhookToleranceSeconds", "300");

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPaymentSecretResolver>();
            services.AddSingleton<IPaymentSecretResolver>(Secrets);
            services.RemoveAll<IStripeClientFactory>();
            services.AddSingleton<IStripeClientFactory>(
                sp => new StripeClientFactory(new StubFactory(StripeHttp), sp.GetRequiredService<StripeOptions>()));
        });
    }

    public void EnsureObserverAttached()
    {
        if (_observerAttached)
            return;

        _observerAttached = true;
        var bus = Services.GetRequiredService<IBusControl>();
        bus.ConnectConsumeObserver(new Observer(ConsumeEvents, PublishedActivations, PublishedRevocations));
    }

    public static string SignStripePayload(string payload, string secret, DateTime? timestampUtc = null)
    {
        var ts = new DateTimeOffset(DateTime.SpecifyKind(timestampUtc ?? DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{payload}"));
        return $"t={ts},v1={Convert.ToHexStringLower(hash)}";
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Observer(
        ConcurrentBag<string> events,
        ConcurrentBag<PurchaseActivatedIntegrationEvent> activations,
        ConcurrentBag<PurchaseAccessRevocationRequestedIntegrationEvent> revocations) : IConsumeObserver
    {
        public Task PreConsume<T>(ConsumeContext<T> context) where T : class
        {
            events.Add($"PreConsume:{typeof(T).Name}");
            if (context.Message is PurchaseActivatedIntegrationEvent act)
                activations.Add(act);
            if (context.Message is PurchaseAccessRevocationRequestedIntegrationEvent rev)
                revocations.Add(rev);
            return Task.CompletedTask;
        }

        public Task PostConsume<T>(ConsumeContext<T> context) where T : class
        {
            events.Add($"PostConsume:{typeof(T).Name}");
            return Task.CompletedTask;
        }

        public Task ConsumeFault<T>(ConsumeContext<T> context, Exception exception) where T : class
        {
            events.Add($"Fault:{typeof(T).Name}:{exception.Message}");
            return Task.CompletedTask;
        }
    }
}

public sealed class StripeTestHttpHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string PathAndQuery, string? Body, Dictionary<string, string> Headers)> Requests { get; } = [];
    public Func<HttpRequestMessage, string?, HttpResponseMessage>? Handler { get; set; }

    public void Reset()
    {
        Requests.Clear();
        Handler = null;
    }

    public void StubAccountProbe(string defaultCurrency = "usd", params string[] balanceCurrencies)
    {
        var currencies = new[] { defaultCurrency }
            .Concat(balanceCurrencies)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var availableJson = string.Join(",", currencies.Select(c => $$"""{"amount":0,"currency":"{{c}}"}"""));
        var pendingJson = availableJson;
        Handler = (req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/account" => Json(HttpStatusCode.OK, $$"""{"id":"acct_test_probe","object":"account","default_currency":"{{currencies[0]}}"}"""),
            "/v1/balance" => Json(HttpStatusCode.OK, $$"""{"object":"balance","livemode":false,"available":[{{availableJson}}],"pending":[{{pendingJson}}]}"""),
            _ => Json(HttpStatusCode.InternalServerError, """{"error":{"type":"api_error","message":"No stub configured"}}""")
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
            headers[h.Key] = string.Join(",", h.Value);
        Requests.Add((request.Method, request.RequestUri?.PathAndQuery ?? string.Empty, body, headers));

        if (Handler is null)
            return Json(HttpStatusCode.InternalServerError, """{"error":{"type":"api_error","message":"No stub configured"}}""");

        return Handler(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}

public sealed class RotatableStripeSecretResolver(Dictionary<string, string> initial) : IPaymentSecretResolver
{
    private readonly ConcurrentDictionary<string, string> _cached = new(initial, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _authoritative = new(initial, StringComparer.Ordinal);
    public int BypassCalls { get; private set; }

    public void Rotate(string name, string nextValue) => _authoritative[name] = nextValue;

    public void ResetToDefaults()
    {
        BypassCalls = 0;
        foreach (var kv in initial)
        {
            _cached[kv.Key] = kv.Value;
            _authoritative[kv.Key] = kv.Value;
        }
    }

    public Task<ErrorOr<string>> ResolveAsync(
        string secretName,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        if (bypassCache)
        {
            BypassCalls++;
            if (_authoritative.TryGetValue(secretName, out var fresh))
            {
                _cached[secretName] = fresh;
                return Task.FromResult<ErrorOr<string>>(fresh);
            }
        }

        if (_cached.TryGetValue(secretName, out var cached))
            return Task.FromResult<ErrorOr<string>>(cached);

        return Task.FromResult<ErrorOr<string>>(
            Error.Conflict("Payments.SecretUnavailable", $"Secret '{secretName}' is missing."));
    }
}
