using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public static class ShamCashHttpClientNames
{
    public const string ClientName = "sham-cash";
}

public static class ShamCashHttpClientExtensions
{
    public static IHttpClientBuilder AddShamCashResilientHttpClient(
        this IServiceCollection services,
        ShamCashOptions options)
    {
        var httpClientBuilder = services.AddHttpClient(ShamCashHttpClientNames.ClientName, (sp, client) =>
        {
            var opts = sp.GetService<ShamCashOptions>() ?? options;
            client.BaseAddress = opts.GetNormalizedBaseUri();
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

#pragma warning disable EXTEXP0001
        httpClientBuilder
            .RemoveAllResilienceHandlers()
#pragma warning restore EXTEXP0001
            .AddResilienceHandler("sham-cash-resilience", (builder, context) =>
            {
                var opts = context.ServiceProvider.GetService<ShamCashOptions>() ?? options;

                builder.AddRetry(new RetryStrategyOptions<HttpResponseMessage>
                {
                    MaxRetryAttempts = 2,
                    ShouldHandle = async args =>
                    {
                        if (args.Outcome.Exception is BrokenCircuitException)
                            return false;

                        var request = args.Outcome.Result?.RequestMessage ?? args.Context.GetRequestMessage();
                        if (request is null)
                            return false;

                        var isCreateInvoice = IsCreateInvoiceRequest(request);
                        var isGet = request.Method == HttpMethod.Get;
                        if (!isCreateInvoice && !isGet)
                            return false;

                        if (isCreateInvoice && args.AttemptNumber >= 1)
                            return false;

                        if (args.Outcome.Exception is HttpRequestException or TimeoutRejectedException or TaskCanceledException)
                            return true;

                        if (args.Outcome.Result is not { } response)
                            return false;

                        if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            if (!isCreateInvoice)
                                return false;

                            return TryGetRetryAfterDelay(response, out var retryDelay)
                                   && retryDelay <= TimeSpan.FromSeconds(2);
                        }

                        if ((int)response.StatusCode >= 500)
                            return true;

                        if (!response.IsSuccessStatusCode)
                        {
                            var code = await TryReadShamCashCodeAsync(response, args.Context.CancellationToken);
                            if (isCreateInvoice)
                                return code is "FETCH_FAILED" or "UPSTREAM_UNAVAILABLE";

                            return code is "FETCH_FAILED" or "UPSTREAM_UNAVAILABLE" or "INTERNAL_ERROR";
                        }

                        return false;
                    },
                    DelayGenerator = args =>
                    {
                        var request = args.Outcome.Result?.RequestMessage ?? args.Context.GetRequestMessage();
                        var isCreateInvoice = request is not null && IsCreateInvoiceRequest(request);

                        if (isCreateInvoice
                            && args.Outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests
                            && TryGetRetryAfterDelay(args.Outcome.Result, out var retryAfter))
                        {
                            return new ValueTask<TimeSpan?>(retryAfter);
                        }

                        if (isCreateInvoice)
                            return new ValueTask<TimeSpan?>(ApplyJitter(opts.CreateInvoiceRetryDelay));

                        var exponentialTicks = opts.GetRetryBaseDelay.Ticks * (1L << args.AttemptNumber);
                        return new ValueTask<TimeSpan?>(ApplyJitter(TimeSpan.FromTicks(exponentialTicks)));
                    }
                });

                builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
                {
                    MinimumThroughput = Math.Max(2, opts.CircuitBreakerMinimumThroughput),
                    FailureRatio = opts.CircuitBreakerFailureRatio,
                    SamplingDuration = TimeSpan.FromSeconds(Math.Max(1, opts.CircuitBreakerSamplingDurationSeconds)),
                    BreakDuration = TimeSpan.FromSeconds(Math.Max(1, opts.CircuitBreakerBreakDurationSeconds)),
                    ShouldHandle = args =>
                    {
                        if (args.Outcome.Exception is HttpRequestException or TimeoutRejectedException or TaskCanceledException)
                            return new ValueTask<bool>(true);

                        if (args.Outcome.Result is { } response)
                        {
                            if (response.StatusCode == HttpStatusCode.TooManyRequests
                                || (int)response.StatusCode is >= 400 and < 500)
                            {
                                return new ValueTask<bool>(false);
                            }

                            return new ValueTask<bool>((int)response.StatusCode >= 500);
                        }

                        return new ValueTask<bool>(false);
                    }
                });

                builder.AddTimeout(new TimeoutStrategyOptions
                {
                    TimeoutGenerator = args =>
                    {
                        var request = args.Context.GetRequestMessage();
                        var isCreateInvoice = request is not null && IsCreateInvoiceRequest(request);
                        return new ValueTask<TimeSpan>(isCreateInvoice
                            ? opts.CreateInvoiceAttemptTimeout
                            : opts.GetAttemptTimeout);
                    }
                });
            });

        return httpClientBuilder;
    }

    internal static bool TryGetRetryAfterDelay(HttpResponseMessage response, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
            return false;

        if (retryAfter.Delta is { } delta)
        {
            delay = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            return true;
        }

        if (retryAfter.Date is { } date)
        {
            var computed = date - DateTimeOffset.UtcNow;
            delay = computed < TimeSpan.Zero ? TimeSpan.Zero : computed;
            return true;
        }

        return false;
    }

    private static bool IsCreateInvoiceRequest(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post
        && request.RequestUri?.AbsolutePath.EndsWith("/invoices", StringComparison.OrdinalIgnoreCase) == true;

    private static TimeSpan ApplyJitter(TimeSpan baseDelay)
    {
        if (baseDelay <= TimeSpan.Zero)
            return TimeSpan.Zero;
        var factor = 0.8 + Random.Shared.NextDouble() * 0.4;
        return TimeSpan.FromTicks((long)(baseDelay.Ticks * factor));
    }

    private static async Task<string?> TryReadShamCashCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content is null)
            return null;

        try
        {
            await response.Content.LoadIntoBufferAsync(ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body))
                return null;

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var codeEl)
                && codeEl.ValueKind == JsonValueKind.String)
            {
                return codeEl.GetString();
            }
        }
        catch
        {
            // Malformed/non-JSON bodies are handled by callers.
        }

        return null;
    }
}
