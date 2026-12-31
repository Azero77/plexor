using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Polly.CircuitBreaker;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashCheckoutAndResilienceTests
{
    [Theory]
    [InlineData("SYP", "SYP", PresentmentMode.Exact, true)]
    [InlineData("USD", "USD", PresentmentMode.Exact, true)]
    [InlineData("EUR", "EUR", PresentmentMode.Exact, false)]
    [InlineData("SYP", "USD", PresentmentMode.Exact, false)]
    [InlineData("SYP", "SYP", PresentmentMode.Adaptive, false)]
    [InlineData("USD", "USD", PresentmentMode.Adaptive, false)]
    public void Supports_only_exact_syp_and_usd_routes(
        string integration,
        string settlement,
        PresentmentMode mode,
        bool expected)
    {
        var provider = CreateProvider(new StubHttpHandler((_, _) => throw new InvalidOperationException()),
            new ShamCashOptions { NoteHmacSecretName = "shamcash/note-hmac" },
            new StubSecretResolver());

        provider.SupportsCurrencyRoute(integration, settlement, mode).Should().Be(expected);
    }

    [Fact]
    public async Task Fails_closed_without_http_when_note_hmac_secret_is_missing_or_not_isolated()
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, "{}")));
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "api-token",
            ["note-secret"] = "note-key"
        });

        var missingSecretProvider = CreateProvider(handler, new ShamCashOptions(), secrets);
        var missingResult = await missingSecretProvider.CreateHostedCheckoutAsync(SampleRequest("cred-secret"), CancellationToken.None);
        missingResult.IsError.Should().BeTrue();
        handler.Requests.Should().BeEmpty();

        var nonIsolatedProvider = CreateProvider(handler, new ShamCashOptions { NoteHmacSecretName = "cred-secret" }, secrets);
        var nonIsolatedResult = await nonIsolatedProvider.CreateHostedCheckoutAsync(SampleRequest("cred-secret"), CancellationToken.None);
        nonIsolatedResult.IsError.Should().BeTrue();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Creates_hosted_invoice_with_idempotency_key_order_id_deterministic_note_and_30m_expiry()
    {
        var sessionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var createdAt = DateTimeOffset.Parse("2026-11-30T12:00:00+03:00");
        var expiresAt = createdAt.AddMinutes(30);
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "api-token-1",
            ["note-secret"] = "note-hmac-key-1"
        });

        string? capturedBody = null;
        string? capturedIdempotencyKey = null;
        string? capturedAuth = null;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedIdempotencyKey = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.SingleOrDefault() : null;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var payload = JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_123",
                    status = "pending",
                    active = true,
                    created_at = createdAt,
                    expires_at = expiresAt,
                    amount = "50000",
                    currency = "SYP",
                    payment_note = ShamCashPaymentNoteGenerator.Generate("note-hmac-key-1", sessionId),
                    receiver_address = "0123456789abcdef0123456789abcdef",
                    receiver_name = "AlphaZero Store",
                    account_id = "acc_1",
                    order_id = sessionId.ToString("D"),
                    payment_url = "https://shamcash-api.com/pay/inv_123"
                }
            });
            return JsonResponse(HttpStatusCode.Created, payload);
        });

        var provider = CreateProvider(handler, new ShamCashOptions { NoteHmacSecretName = "note-secret" }, secrets);
        var result = await provider.CreateHostedCheckoutAsync(SampleRequest("cred-secret", sessionId), CancellationToken.None);

        result.IsError.Should().BeFalse(result.IsError
            ? string.Join(", ", result.Errors.Select(e => $"{e.Code}: {e.Description}"))
            : string.Empty);
        capturedAuth.Should().Be("Bearer api-token-1");
        capturedIdempotencyKey.Should().Be(sessionId.ToString("D"));

        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("hosted").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("order_id").GetString().Should().Be(sessionId.ToString("D"));
        doc.RootElement.GetProperty("amount").GetString().Should().Be("50000");
        doc.RootElement.GetProperty("currency").GetString().Should().Be("SYP");
        doc.RootElement.GetProperty("expires_in_minutes").GetInt32().Should().Be(30);
        var expectedNote = ShamCashPaymentNoteGenerator.Generate("note-hmac-key-1", sessionId);
        doc.RootElement.GetProperty("payment_note").GetString().Should().Be(expectedNote);

        result.Value.ExternalCheckoutId.Should().Be("inv_123");
        result.Value.HostedUrl.Should().Be("https://shamcash-api.com/pay/inv_123");
        result.Value.ExpiresAt.Should().Be(expiresAt.UtcDateTime);
        result.Value.Metadata.PaymentNote.Should().Be(expectedNote);
        result.Value.Metadata.ReceiverAddress.Should().Be("0123456789abcdef0123456789abcdef");
        result.Value.Metadata.ReceiverName.Should().Be("AlphaZero Store");
        result.Value.IsExpiredAtProvider.Should().BeFalse();
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("cancelled")]
    public async Task Existing_invoice_status_expired_or_cancelled_unpaid_signals_roll_forward(string providerStatus)
    {
        var sessionId = Guid.NewGuid();
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "api-token-1",
            ["note-secret"] = "note-hmac-key-1"
        });

        var handler = new StubHttpHandler((req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            req.RequestUri!.AbsolutePath.Should().EndWith("/invoices/inv_old");
            var payload = JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_old",
                    status = providerStatus,
                    active = false,
                    created_at = DateTimeOffset.UtcNow.AddMinutes(-35),
                    expires_at = DateTimeOffset.UtcNow.AddMinutes(-5),
                    amount = "50000",
                    currency = "SYP",
                    payment_note = ShamCashPaymentNoteGenerator.Generate("note-hmac-key-1", sessionId),
                    receiver_address = "0123456789abcdef0123456789abcdef",
                    receiver_name = "AlphaZero Store",
                    account_id = "acc_1",
                    order_id = sessionId.ToString("D"),
                    payment_url = "https://shamcash-api.com/pay/inv_old",
                    payment_result = (string?)null
                }
            });
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, payload));
        });

        var provider = CreateProvider(handler, new ShamCashOptions { NoteHmacSecretName = "note-secret" }, secrets);
        var result = await provider.CreateHostedCheckoutAsync(
            SampleRequest("cred-secret", sessionId, existingExternalId: "inv_old"),
            CancellationToken.None);

        result.IsError.Should().BeFalse(result.IsError
            ? string.Join(", ", result.Errors.Select(e => $"{e.Code}: {e.Description}"))
            : string.Empty);
        result.Value.IsExpiredAtProvider.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "VALIDATION_ERROR")]
    [InlineData(HttpStatusCode.Conflict, "PAYMENT_NOTE_IN_USE")]
    [InlineData(HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT")]
    public async Task Definitive_contract_errors_expire_wedged_pending_session_when_external_id_is_null(
        HttpStatusCode statusCode,
        string shamCashCode)
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(JsonResponse(statusCode, $$"""
            { "status": "error", "code": "{{shamCashCode}}", "message": "rejected", "data": null }
            """)));

        var fixture = new OrchestrationFixture(handler);
        var result = await fixture.SendCreateCheckoutAsync();

        result.IsError.Should().BeTrue();
        fixture.Sessions.Should().ContainSingle();
        fixture.Sessions[0].Status.Should().Be(CheckoutSessionStatus.Expired);
        fixture.Sessions[0].ExternalCheckoutId.Should().BeNull();
    }

    [Fact]
    public async Task Transient_5xx_or_rate_limit_retains_pending_session_for_safe_retry()
    {
        var handler = new StubHttpHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests, """
            { "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "slow down", "data": null }
            """, retryAfterSeconds: 30)));

        var fixture = new OrchestrationFixture(handler);
        var result = await fixture.SendCreateCheckoutAsync();

        result.IsError.Should().BeTrue();
        fixture.Sessions.Should().ContainSingle();
        fixture.Sessions[0].Status.Should().Be(CheckoutSessionStatus.Pending);
        fixture.Sessions[0].ExternalCheckoutId.Should().BeNull();
    }

    [Fact]
    public async Task Http_client_overrides_service_defaults_so_get_never_retries_429_and_retries_502_twice()
    {
        var get429Count = 0;
        var get502Count = 0;
        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("rate-limited"))
            {
                get429Count++;
                return Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests,
                    """{ "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "limit", "data": null }""",
                    retryAfterSeconds: 5));
            }

            get502Count++;
            return Task.FromResult(get502Count < 3
                ? JsonResponse(HttpStatusCode.BadGateway, """{ "status": "error", "code": "FETCH_FAILED", "message": "upstream", "data": null }""")
                : JsonResponse(HttpStatusCode.OK, """{ "status": "success", "code": "SUCCESS", "message": "ok", "data": {} }"""));
        });

        await using var sp = BuildResilientClientProvider(handler);
        var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ShamCashHttpClientNames.ClientName);

        var r429 = await client.GetAsync("accounts/rate-limited");
        r429.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        get429Count.Should().Be(1, "StandardResilienceHandler default 429 retry must be removed");

        var r502 = await client.GetAsync("accounts/recovering");
        r502.StatusCode.Should().Be(HttpStatusCode.OK);
        get502Count.Should().Be(3, "GET retries 502 up to 2 times");
    }

    [Fact]
    public async Task Post_invoices_retries_502_once_and_respects_retry_after_at_most_2_seconds()
    {
        var post502Count = 0;
        var post429ShortCount = 0;
        var post429LongCount = 0;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (body.Contains("case-502"))
            {
                post502Count++;
                return JsonResponse(HttpStatusCode.BadGateway,
                    """{ "status": "error", "code": "UPSTREAM_UNAVAILABLE", "message": "bad gw", "data": null }""");
            }

            if (body.Contains("case-429-short"))
            {
                post429ShortCount++;
                return post429ShortCount == 1
                    ? JsonResponse(HttpStatusCode.TooManyRequests,
                        """{ "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "wait", "data": null }""",
                        retryAfterSeconds: 1)
                    : JsonResponse(HttpStatusCode.Created,
                        """{ "status": "success", "code": "SUCCESS", "message": "ok", "data": {} }""");
            }

            post429LongCount++;
            return JsonResponse(HttpStatusCode.TooManyRequests,
                """{ "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "wait long", "data": null }""",
                retryAfterSeconds: 15);
        });

        await using var sp = BuildResilientClientProvider(handler);
        var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ShamCashHttpClientNames.ClientName);

        var res502 = await client.PostAsync("invoices", new StringContent("{\"tag\":\"case-502\"}", Encoding.UTF8, "application/json"));
        res502.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        post502Count.Should().Be(2, "POST /invoices performs at most 1 quick transient retry");

        var res429Short = await client.PostAsync("invoices", new StringContent("{\"tag\":\"case-429-short\"}", Encoding.UTF8, "application/json"));
        res429Short.StatusCode.Should().Be(HttpStatusCode.Created);
        post429ShortCount.Should().Be(2, "POST /invoices retries once when Retry-After <= 2s");

        var res429Long = await client.PostAsync("invoices", new StringContent("{\"tag\":\"case-429-long\"}", Encoding.UTF8, "application/json"));
        res429Long.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        post429LongCount.Should().Be(1, "POST /invoices fails promptly when Retry-After > 2s");
    }

    [Fact]
    public async Task Circuit_breaker_ignores_429_and_4xx_and_opens_only_on_5xx_or_transport_failures()
    {
        var mode = "429";
        var upstreamCalls = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            upstreamCalls++;
            return mode switch
            {
                "429" => Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests,
                    """{ "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "429", "data": null }""", retryAfterSeconds: 30)),
                "401" => Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized,
                    """{ "status": "error", "code": "AUTH_INVALID", "message": "401", "data": null }""")),
                "409" => Task.FromResult(JsonResponse(HttpStatusCode.Conflict,
                    """{ "status": "error", "code": "PAYMENT_NOTE_IN_USE", "message": "409", "data": null }""")),
                _ => Task.FromResult(JsonResponse(HttpStatusCode.BadGateway,
                    """{ "status": "error", "code": "UPSTREAM_UNAVAILABLE", "message": "502", "data": null }"""))
            };
        });

        await using var sp = BuildResilientClientProvider(handler, opts =>
        {
            opts.CircuitBreakerMinimumThroughput = 4;
            opts.CircuitBreakerFailureRatio = 0.5;
            opts.CircuitBreakerBreakDurationSeconds = 30;
            opts.GetRetryBaseDelay = TimeSpan.FromMilliseconds(1);
            opts.CreateInvoiceRetryDelay = TimeSpan.FromMilliseconds(1);
        });
        var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ShamCashHttpClientNames.ClientName);

        // 10 x 429, 401, 409 must NEVER trip the circuit breaker
        for (var i = 0; i < 4; i++)
        {
            (await client.GetAsync("balances")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            mode = "401";
            (await client.GetAsync("balances")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            mode = "409";
            (await client.PostAsync("invoices", new StringContent("{}", Encoding.UTF8, "application/json")))
                .StatusCode.Should().Be(HttpStatusCode.Conflict);
            mode = "429";
        }

        // Now trigger 502 failures to exceed 50% failure ratio across the sampling window
        mode = "502";
        for (var i = 0; i < 8; i++)
        {
            try
            {
                await client.PostAsync("invoices", new StringContent("{}", Encoding.UTF8, "application/json"));
            }
            catch (BrokenCircuitException)
            {
                break;
            }
        }

        var callsBeforeOpenCheck = upstreamCalls;
        var act = async () => await client.GetAsync("balances");
        await act.Should().ThrowAsync<BrokenCircuitException>();
        upstreamCalls.Should().Be(callsBeforeOpenCheck, "open circuit must short-circuit without calling upstream");
    }

    [Fact]
    public async Task Auth_invalid_401_bypasses_secret_cache_once_and_retries_with_rotated_token()
    {
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "stale-token",
            ["note-secret"] = "note-key"
        }, rotatedValues: new Dictionary<string, string>
        {
            ["cred-secret"] = "fresh-token"
        });

        var seenTokens = new List<string?>();
        var handler = new StubHttpHandler((req, _) =>
        {
            var token = req.Headers.Authorization?.Parameter;
            seenTokens.Add(token);
            if (token != "fresh-token")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized,
                    """{ "status": "error", "code": "AUTH_INVALID", "message": "revoked", "data": null }"""));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "status": "success",
                  "code": "SUCCESS",
                  "message": "ok",
                  "data": { "account_id": "acc_1", "balances": [] }
                }
                """));
        });

        await using var sp = BuildResilientClientProvider(handler, secretResolver: secrets);
        var apiClient = sp.GetRequiredService<ShamCashApiClient>();

        var result = await apiClient.GetBalancesAsync("cred-secret", "acc_1", CancellationToken.None);

        result.IsError.Should().BeFalse(result.IsError
            ? string.Join(", ", result.Errors.Select(e => $"{e.Code}: {e.Description}"))
            : string.Empty);
        seenTokens.Should().Equal("stale-token", "fresh-token");
        secrets.BypassCalls.Should().Be(1);
    }

    [Fact]
    public async Task Auth_invalid_401_fails_after_single_cache_bypass_when_refreshed_token_also_unauthorized()
    {
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "stale-token"
        }, rotatedValues: new Dictionary<string, string>
        {
            ["cred-secret"] = "still-bad-token"
        });

        var callCount = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized,
                """{ "status": "error", "code": "AUTH_INVALID", "message": "revoked", "data": null }"""));
        });

        await using var sp = BuildResilientClientProvider(handler, secretResolver: secrets);
        var apiClient = sp.GetRequiredService<ShamCashApiClient>();

        var result = await apiClient.GetBalancesAsync("cred-secret", "acc_1", CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("ShamCash.AuthenticationFailed");
        callCount.Should().Be(2);
        secrets.BypassCalls.Should().Be(1);
    }

    [Fact]
    public async Task Session_expired_401_maps_to_session_expired_without_secret_cache_bypass()
    {
        var secrets = new StubSecretResolver(new Dictionary<string, string>
        {
            ["cred-secret"] = "valid-api-token"
        }, rotatedValues: new Dictionary<string, string>
        {
            ["cred-secret"] = "rotated-api-token"
        });

        var callCount = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized,
                """{ "status": "error", "code": "SHAMCASH_SESSION_EXPIRED", "message": "Wallet session expired", "data": null }"""));
        });

        await using var sp = BuildResilientClientProvider(handler, secretResolver: secrets);
        var apiClient = sp.GetRequiredService<ShamCashApiClient>();

        var result = await apiClient.GetBalancesAsync("cred-secret", "acc_1", CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("ShamCash.SHAMCASH_SESSION_EXPIRED");
        callCount.Should().Be(1);
        secrets.BypassCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "SUBSCRIPTION_UNAVAILABLE", "ShamCash.SUBSCRIPTION_UNAVAILABLE")]
    [InlineData(HttpStatusCode.Forbidden, "PAID_SUBSCRIPTION_REQUIRED", "ShamCash.PAID_SUBSCRIPTION_REQUIRED")]
    [InlineData(HttpStatusCode.Conflict, "RECEIVER_ADDRESS_UNAVAILABLE", "ShamCash.RECEIVER_ADDRESS_UNAVAILABLE")]
    [InlineData(HttpStatusCode.Unauthorized, "AUTH_MISSING", "ShamCash.AuthenticationFailed")]
    [InlineData(HttpStatusCode.Unauthorized, null, "ShamCash.AuthenticationFailed")]
    public async Task Envelope_code_drives_error_mapping_before_http_status_fallback(
        HttpStatusCode statusCode,
        string? envelopeCode,
        string expectedErrorCode)
    {
        var secrets = new StubSecretResolver(new Dictionary<string, string> { ["cred-secret"] = "token-1" });
        var body = envelopeCode is null
            ? """{ "status": "error", "message": "unauthorized", "data": null }"""
            : $$"""{ "status": "error", "code": "{{envelopeCode}}", "message": "err", "data": null }""";

        var handler = new StubHttpHandler((_, _) => Task.FromResult(JsonResponse(statusCode, body)));

        await using var sp = BuildResilientClientProvider(handler, secretResolver: secrets);
        var apiClient = sp.GetRequiredService<ShamCashApiClient>();

        var result = await apiClient.GetBalancesAsync("cred-secret", "acc_1", CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be(expectedErrorCode);
    }

    [Fact]
    public async Task Get_429_records_shared_cooldown_across_balances_transactions_and_invoice_reads_and_formats_iso_offsets()
    {
        var secrets = new StubSecretResolver(new Dictionary<string, string> { ["cred-secret"] = "token-1" });
        var calls = 0;
        string? txQuery = null;

        var handler = new StubHttpHandler((req, _) =>
        {
            calls++;
            if (req.RequestUri!.AbsolutePath.EndsWith("/transactions"))
            {
                txQuery = req.RequestUri.Query;
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                    { "status": "success", "code": "SUCCESS", "message": "ok", "data": { "account_id": "acc_1", "transactions": [] } }
                    """));
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/balances"))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests,
                    """{ "status": "error", "code": "RATE_LIMIT_EXCEEDED", "message": "slow", "data": null }""",
                    retryAfterSeconds: 30));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{}"));
        });

        await using var sp = BuildResilientClientProvider(handler, secretResolver: secrets);
        var apiClient = sp.GetRequiredService<ShamCashApiClient>();

        var txRes = await apiClient.GetTransactionsAsync(
            "cred-secret",
            "acc_1",
            new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc),
            2,
            50,
            CancellationToken.None);
        txRes.IsError.Should().BeFalse();
        Uri.UnescapeDataString(txQuery!).Should().Contain("start_at=2026-11-30T10:00:00+00:00");
        Uri.UnescapeDataString(txQuery!).Should().Contain("end_at=2026-11-30T12:00:00+00:00");

        var balRes = await apiClient.GetBalancesAsync("cred-secret", "acc_1", CancellationToken.None);
        balRes.IsError.Should().BeTrue();
        balRes.FirstError.Code.Should().Be("ShamCash.RateLimited");

        var callsBeforeCooldownCheck = calls;
        var blockedTx = await apiClient.GetTransactionsAsync("cred-secret", "acc_1", null, null, null, 20, CancellationToken.None);
        var blockedInv = await apiClient.GetInvoiceAsync("cred-secret", "acc_1", "inv_1", CancellationToken.None);

        blockedTx.IsError.Should().BeTrue();
        blockedTx.FirstError.Code.Should().Be("ShamCash.RateLimited");
        blockedInv.IsError.Should().BeTrue();
        blockedInv.FirstError.Code.Should().Be("ShamCash.RateLimited");
        calls.Should().Be(callsBeforeCooldownCheck, "shared RetryAfterUntil cooldown must block upstream calls");
    }

    private static ServiceProvider BuildResilientClientProvider(
        StubHttpHandler handler,
        Action<ShamCashOptions>? configure = null,
        IPaymentSecretResolver? secretResolver = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(new FixedClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc)));
        services.AddSingleton(secretResolver ?? new StubSecretResolver());

        // Mimic AlphaZero.ServiceDefaults ConfigureHttpClientDefaults
        services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler();
        });

        var options = new ShamCashOptions
        {
            BaseUrl = "https://shamcash.unit.test/v1/",
            NoteHmacSecretName = "note-secret",
            GetRetryBaseDelay = TimeSpan.FromMilliseconds(5),
            CreateInvoiceRetryDelay = TimeSpan.FromMilliseconds(5)
        };
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<ShamCashRateLimitCoordinator>();
        services.AddShamCashResilientHttpClient(options)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddScoped<ShamCashApiClient>();

        return services.BuildServiceProvider();
    }

    private static ShamCashCheckoutProvider CreateProvider(
        StubHttpHandler handler,
        ShamCashOptions options,
        IPaymentSecretResolver secrets)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(new FixedClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc)));
        services.AddSingleton(secrets);
        services.AddSingleton(options);
        services.AddSingleton<ShamCashRateLimitCoordinator>();
        services.AddShamCashResilientHttpClient(options)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddScoped<ShamCashApiClient>();
        var sp = services.BuildServiceProvider();

        return new ShamCashCheckoutProvider(
            sp.GetRequiredService<ShamCashApiClient>(),
            secrets,
            options,
            NullLogger<ShamCashCheckoutProvider>.Instance);
    }

    private static HostedCheckoutRequest SampleRequest(
        string credentialSecretName,
        Guid? sessionId = null,
        string? existingExternalId = null) =>
        new(
            Guid.NewGuid(),
            "sham-cash",
            ProviderEnvironment.Test,
            "acc_1",
            credentialSecretName,
            Guid.NewGuid(),
            sessionId ?? Guid.NewGuid(),
            Money.Create(50000m, "SYP").Value,
            "SYP",
            "SYP",
            PresentmentMode.Exact,
            "Course Plan",
            existingExternalId);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json, int? retryAfterSeconds = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (retryAfterSeconds is { } seconds)
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public ConcurrentBag<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return responder(request, cancellationToken);
        }
    }

    private sealed class StubSecretResolver(
        Dictionary<string, string>? initial = null,
        Dictionary<string, string>? rotatedValues = null) : IPaymentSecretResolver
    {
        private readonly Dictionary<string, string> _initial = initial ?? new();
        private readonly Dictionary<string, string> _rotated = rotatedValues ?? new();
        public int BypassCalls { get; private set; }

        public Task<ErrorOr<string>> ResolveAsync(
            string secretName,
            bool bypassCache = false,
            CancellationToken cancellationToken = default)
        {
            if (bypassCache)
            {
                BypassCalls++;
                if (_rotated.TryGetValue(secretName, out var rotated))
                    return Task.FromResult<ErrorOr<string>>(rotated);
            }

            return _initial.TryGetValue(secretName, out var value)
                ? Task.FromResult<ErrorOr<string>>(value)
                : Task.FromResult<ErrorOr<string>>(Error.Conflict("Payments.SecretUnavailable", $"Missing {secretName}"));
        }
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class OrchestrationFixture
    {
        private readonly ServiceProvider _sp;
        private readonly StubRepo _repo;
        private readonly Product _product;
        private readonly Price _price;
        private readonly Guid _routeId;

        public List<CheckoutSession> Sessions => _repo.Sessions;

        public OrchestrationFixture(StubHttpHandler handler)
        {
            var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            var clock = new FixedClock(now);
            _product = Product.Create(Guid.NewGuid(), Guid.NewGuid(), "CoursePlan", Guid.NewGuid(), Guid.NewGuid(),
                "az:course:t:courses/course/c/plan/p", "Plan", SourceAvailability.Available, 1, now).Value;
            _price = Price.Create(Guid.NewGuid(), _product.TenantId, _product.Id, Money.Create(50000m, "SYP").Value,
                Guid.NewGuid(), now).Value;
            var settings = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), _product.TenantId, true, 0.25m, null,
                Guid.NewGuid(), now).Value;
            var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("sham-cash").Value,
                ProviderEnvironment.Test, "acc_1", ProviderAccountStatus.Active, "cred-secret", "webhook-secret", now).Value;
            _routeId = Guid.NewGuid();
            account.ConfigureCurrencyRoute(_routeId, "SYP", "SYP", PresentmentMode.Exact, true, 0, 0, 0, true, true, now);
            _repo = new StubRepo(_product, _price, settings, [account]);

            var secrets = new StubSecretResolver(new Dictionary<string, string>
            {
                ["cred-secret"] = "api-token",
                ["note-secret"] = "note-key"
            });
            var options = new ShamCashOptions
            {
                BaseUrl = "https://shamcash.unit.test/v1/",
                NoteHmacSecretName = "note-secret",
                GetRetryBaseDelay = TimeSpan.FromMilliseconds(1),
                CreateInvoiceRetryDelay = TimeSpan.FromMilliseconds(1)
            };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IClock>(clock);
            services.AddSingleton<ICheckoutRepository>(_repo);
            services.AddSingleton<ICheckoutSessionLifecycleRepository>(_repo);
            services.AddSingleton<IPayableEligibilityChecker>(new StubPayableEligibilityChecker());
            services.AddSingleton<IPaymentSecretResolver>(secrets);
            services.AddSingleton(options);
            services.AddSingleton<ShamCashRateLimitCoordinator>();
            services.AddShamCashResilientHttpClient(options).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddScoped<ShamCashApiClient>();
            services.AddScoped<ICheckoutProvider, ShamCashCheckoutProvider>();
            services.AddScoped<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(IPaymentsModule).Assembly));
            _sp = services.BuildServiceProvider();
        }

        public async Task<ErrorOr<CreateCheckoutSessionResult>> SendCreateCheckoutAsync()
        {
            await using var scope = _sp.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ISender>().Send(
                new CreateCheckoutSession(_product.TenantId, Guid.NewGuid(), _product.Id, _price.Id, _routeId));
        }

        private sealed class StubPayableEligibilityChecker : IPayableEligibilityChecker
        {
            public Task<ErrorOr<bool>> HasActiveEntitlementAsync(Guid tenantId, Guid userId, string itemType,
                string targetResourceArn, CancellationToken cancellationToken) =>
                Task.FromResult<ErrorOr<bool>>(false);
        }

        private sealed class StubRepo(
            Product product,
            Price price,
            AcademyPaymentSettings settings,
            IReadOnlyList<ProviderConfiguration> providers) : ICheckoutRepository, ICheckoutSessionLifecycleRepository
        {
            public List<CheckoutSession> Sessions { get; } = [];
            public Task<Product?> GetProductAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) => Task.FromResult<Product?>(product);
            public Task<Price?> GetActivePriceAsync(Guid tenantId, Guid productId, Guid priceId, CancellationToken cancellationToken) => Task.FromResult<Price?>(price);
            public Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult<AcademyPaymentSettings?>(settings);
            public Task<IReadOnlyList<ProviderConfiguration>> GetProviderConfigurationsAsync(CancellationToken cancellationToken) => Task.FromResult(providers);
            public Task<CheckoutSession?> GetPendingSessionAsync(Guid userId, Guid productId, CancellationToken cancellationToken) =>
                Task.FromResult(Sessions.SingleOrDefault(s => s.UserId == userId && s.ProductId == productId && s.Status == CheckoutSessionStatus.Pending));
            public Task AddSessionAsync(CheckoutSession session, CancellationToken cancellationToken) { Sessions.Add(session); return Task.CompletedTask; }
            public Task UpdateSessionAsync(CheckoutSession session, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<CheckoutSession?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken) => Task.FromResult(Sessions.SingleOrDefault(s => s.Id == sessionId));
            public Task UpdateAsync(CheckoutSession session, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
