using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Modules.Payments.IntegrationEvents;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;
using Response = WireMock.ResponseBuilders.Response;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public class RealShamCashPaymentsApiFactory : PaymentsApiFactory
{
    public const string NoteHmacSecretName = "shamcash/test/note-hmac";
    public const string NoteHmacSecretValue = "test-note-hmac-secret-value-0123456789";
    public const string WebhookSecretName = "shamcash/test/webhook-key";
    public const string WebhookSecretValue = "test-shamcash-webhook";

    public WireMockServer WireMock { get; } = WireMockServer.Start();
    public ConcurrentBag<PurchaseActivatedIntegrationEvent> PublishedActivations { get; } = [];
    public ConcurrentBag<PurchaseAccessRevocationRequestedIntegrationEvent> PublishedRevocations { get; } = [];
    public ConcurrentBag<string> ConsumeEvents { get; } = [];
    private bool _observerAttached;
    public RotatableTestSecretResolver Secrets { get; } = new(new Dictionary<string, string>
    {
        [ConfiguredShamCashSecretName] = ConfiguredShamCashSecretValue,
        [WebhookSecretName] = WebhookSecretValue,
        [NoteHmacSecretName] = NoteHmacSecretValue
    });

    protected override bool OwnsDatabase => false;
    protected override bool RegisterFakeShamCashCheckout => false;

    public void UseSharedDatabase(PaymentsApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Payments:ShamCash:BaseUrl", $"{WireMock.Url}/v1/");
        builder.UseSetting("Payments:ShamCash:NoteHmacSecretName", NoteHmacSecretName);
        builder.UseSetting("Payments:ShamCash:GetRetryBaseDelay", "00:00:00.020");
        builder.UseSetting("Payments:ShamCash:CreateInvoiceRetryDelay", "00:00:00.020");
        builder.UseSetting("Payments:ShamCash:CircuitBreakerMinimumThroughput", "100");

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPaymentSecretResolver>();
            services.AddSingleton<IPaymentSecretResolver>(Secrets);
        });
    }

    public void EnsureActivationObserverAttached()
    {
        if (_observerAttached)
            return;

        _observerAttached = true;
        var bus = Services.GetRequiredService<IBusControl>();
        bus.ConnectConsumeObserver(new DiagnosticConsumeObserver(ConsumeEvents, PublishedActivations, PublishedRevocations));
    }

    public override async Task DisposeAsync()
    {
        WireMock.Stop();
        WireMock.Dispose();
        await base.DisposeAsync();
    }

    private sealed class DiagnosticConsumeObserver(
        ConcurrentBag<string> events,
        ConcurrentBag<PurchaseActivatedIntegrationEvent> activations,
        ConcurrentBag<PurchaseAccessRevocationRequestedIntegrationEvent> revocations) : IConsumeObserver
    {
        public Task PreConsume<T>(ConsumeContext<T> context) where T : class
        {
            events.Add($"PreConsume:{typeof(T).Name}");
            if (context.Message is PurchaseActivatedIntegrationEvent evt)
                activations.Add(evt);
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
            events.Add($"Fault:{typeof(T).Name}:{exception.GetType().Name}:{exception.Message}");
            return Task.CompletedTask;
        }
    }

    public sealed class RotatableTestSecretResolver(Dictionary<string, string> initial) : IPaymentSecretResolver
    {
        private readonly ConcurrentDictionary<string, string> _cached = new(initial, StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _authoritative = new(initial, StringComparer.Ordinal);
        public int BypassCalls { get; private set; }

        public void Rotate(string secretName, string newAuthoritativeValue) =>
            _authoritative[secretName] = newAuthoritativeValue;

        public void ResetToDefaults()
        {
            BypassCalls = 0;
            foreach (var kvp in initial)
            {
                _cached[kvp.Key] = kvp.Value;
                _authoritative[kvp.Key] = kvp.Value;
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

            if (_authoritative.TryGetValue(secretName, out var auth))
            {
                _cached[secretName] = auth;
                return Task.FromResult<ErrorOr<string>>(auth);
            }

            return Task.FromResult<ErrorOr<string>>(
                Error.Conflict("Payments.SecretUnavailable", $"Secret '{secretName}' missing."));
        }
    }
}

[Collection("PaymentsApi")]
public sealed class ShamCashEndToEndTests : IClassFixture<RealShamCashPaymentsApiFactory>, IAsyncLifetime
{
    private readonly RealShamCashPaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public ShamCashEndToEndTests(RealShamCashPaymentsApiFactory factory, PaymentsApiFactory primaryFactory)
    {
        _factory = factory;
        _primaryFactory = primaryFactory;
        _factory.UseSharedDatabase(primaryFactory);
    }

    public async Task InitializeAsync()
    {
        _factory.WireMock.Reset();
        _factory.Secrets.ResetToDefaults();
        _factory.PublishedActivations.Clear();
        _factory.ConsumeEvents.Clear();
        using var _ = _factory.CreateClient();
        _factory.EnsureActivationObserverAttached();

        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public async Task DisposeAsync()
    {
        foreach (var accountId in _createdAccountIds)
        {
            await ExecuteSqlAsync(
                "UPDATE \"Payments\".\"ProviderAccounts\" SET \"Status\" = 'Disabled' WHERE \"Id\" = @id;",
                ("id", accountId));
        }
        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task Exact_syp_checkout_and_overlapping_transactions_plus_invoice_webhooks_converge_to_one_purchase_and_activation()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 75000m);
        var now = DateTime.UtcNow;
        var invoiceId = $"inv_{Guid.NewGuid():N}";
        var txnId = Random.Shared.NextInt64(100_000_000, 999_999_999);
        string? createdPaymentNote = null;

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                using var doc = JsonDocument.Parse(req.Body!);
                createdPaymentNote = doc.RootElement.GetProperty("payment_note").GetString();
                var orderId = doc.RootElement.GetProperty("order_id").GetString();
                return new WireMock.ResponseMessage
                {
                    StatusCode = 201,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>
                    {
                        ["Content-Type"] = new("application/json")
                    },
                    BodyData = new WireMock.Util.BodyData
                    {
                        DetectedBodyType = WireMock.Types.BodyType.String,
                        BodyAsString = JsonSerializer.Serialize(new
                        {
                            status = "success",
                            code = "SUCCESS",
                            message = "ok",
                            data = new
                            {
                                invoice_id = invoiceId,
                                status = "pending",
                                active = true,
                                created_at = new DateTimeOffset(now, TimeSpan.Zero),
                                expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                                amount = "75000",
                                currency = "SYP",
                                payment_note = createdPaymentNote,
                                receiver_address = "0123456789abcdef0123456789abcdef",
                                receiver_name = "AlphaZero Store",
                                account_id = env.ExternalAccountId,
                                order_id = orderId,
                                payment_url = $"https://shamcash-api.com/pay/{invoiceId}"
                            }
                        })
                    }
                };
            }));

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        var checkoutRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        checkoutRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var checkout = await checkoutRes.Content.ReadFromJsonAsync<CheckoutDto>();
        checkout!.ExternalCheckoutId.Should().Be(invoiceId);
        checkout.HostedUrl.Should().Be($"https://shamcash-api.com/pay/{invoiceId}");
        checkout.Metadata.PaymentNote.Should().Be(createdPaymentNote);
        checkout.Metadata.PaymentNote.Should().MatchRegex("^AZ1-[A-Z2-7]{10}$");
        checkout.Metadata.ReceiverAddress.Should().Be("0123456789abcdef0123456789abcdef");

        // Configure GET /invoices/{invoiceId} for /transactions enrichment (using numeric transaction_id & amount quirks)
        var paidAt = now.AddMinutes(2);
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{invoiceId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = invoiceId,
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(now, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                        amount = 75000,
                        currency = "SYP",
                        payment_result = "exact",
                        account_id = env.ExternalAccountId,
                        order_id = checkout.SessionId.ToString("D"),
                        payment = new
                        {
                            transaction_id = txnId,
                            amount = 75000,
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                        }
                    }
                })));

        // Deliver /transactions webhook first (no order_id / invoice_id, numeric transaction_id & amount)
        using var anonClient = _factory.CreateClient();
        var txPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = env.ExternalAccountId,
                transactions = new[]
                {
                    new
                    {
                        transaction_id = txnId,
                        direction = "incoming",
                        amount = 75000,
                        currency = "SYP",
                        payment_note = createdPaymentNote,
                        peer_address = "a123456789abcdef0123456789abcdef",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            }
        }));

        var txEventId = $"sc-evt-tx-{Guid.NewGuid():N}";
        var txWebhookRes = await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/transactions",
            txEventId, txPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue);
        txWebhookRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var txIngest = await txWebhookRes.Content.ReadFromJsonAsync<IngestDto>();

        var immediateOutboxCount = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"OutboxMessage\";");
        var immediateOutcome = await NullableStringSqlAsync(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", txIngest!.EventId));

        // Wait for outbox + ProcessWebhookEventConsumer to process /transactions
        await WaitUntilWebhookAsync(txIngest.EventId, "Processed", TimeSpan.FromSeconds(10),
            $"immediateOutbox={immediateOutboxCount}, immediateOutcome={immediateOutcome ?? "null"}");

        // Now deliver overlapping /invoice webhook for the SAME transaction_id
        var invPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = env.ExternalAccountId,
                invoices = new[]
                {
                    new
                    {
                        invoice_id = invoiceId,
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(now, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                        amount = "75000",
                        currency = "SYP",
                        payment_result = "exact",
                        account_id = env.ExternalAccountId,
                        order_id = checkout.SessionId.ToString("D"),
                        payment = new
                        {
                            transaction_id = txnId.ToString(),
                            amount = "75000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                        }
                    }
                }
            }
        }));

        var invEventId = $"sc-evt-inv-{Guid.NewGuid():N}";
        var invWebhookRes = await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/invoice",
            invEventId, invPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue);
        invWebhookRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var invIngest = await invWebhookRes.Content.ReadFromJsonAsync<IngestDto>();

        await WaitUntilAsync(async () =>
            await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", invIngest!.EventId)) == "Duplicate",
            timeout: TimeSpan.FromSeconds(20));

        // Assert convergence: 1 movement, 1 Purchase, 1 Capture Ledger entry, 1 PurchaseActivatedIntegrationEvent
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\" WHERE \"ProviderAccountId\"=@p;",
            ("p", env.AccountId))).Should().Be(1);
        var purchaseId = await ScalarSqlAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", checkout.SessionId));
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", checkout.SessionId))).Should().Be(1);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" l JOIN \"Payments\".\"Purchases\" p ON l.\"PurchaseId\" = p.\"Id\" WHERE p.\"CheckoutSessionId\"=@s AND l.\"Type\"='Capture';",
            ("s", checkout.SessionId))).Should().Be(1);

        await WaitUntilAsync(
            () => Task.FromResult(_factory.PublishedActivations.Any(e => e.PurchaseId == purchaseId)),
            timeout: TimeSpan.FromSeconds(15));
        _factory.PublishedActivations.Count(e => e.PurchaseId == purchaseId).Should().Be(1);

        var purchasesRes = await studentClient.GetAsync("/payments/purchases");
        purchasesRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await purchasesRes.Content.ReadAsStringAsync()).Should().Contain(purchaseId.ToString("D"));

        var purchaseDetailRes = await studentClient.GetAsync($"/payments/purchases/{purchaseId}");
        purchaseDetailRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await purchaseDetailRes.Content.ReadAsStringAsync()).Should().Contain(invoiceId);
    }

    [Fact]
    public async Task Exact_usd_checkout_and_late_observed_in_window_transfer_completes_expired_session()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 29.50m);
        var createdAt = DateTime.UtcNow.AddMinutes(-35);
        var expiresAt = createdAt.AddMinutes(30); // expired 5 mins ago
        var invoiceId = $"inv_usd_{Guid.NewGuid():N}";
        var txnId = $"77{Random.Shared.Next(100000, 999999)}";

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = invoiceId,
                        status = "pending",
                        active = true,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "29.5",
                        currency = "USD",
                        receiver_address = "0123456789abcdef0123456789abcdef",
                        receiver_name = "AlphaZero Store",
                        account_id = env.ExternalAccountId,
                        payment_url = $"https://shamcash-api.com/pay/{invoiceId}"
                    }
                })));

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        var checkoutRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        checkoutRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var checkout = await checkoutRes.Content.ReadFromJsonAsync<CheckoutDto>();

        // Mark session locally Expired (simulating sweeper expiry before delayed webhook arrives)
        await ExecuteSqlAsync("""
            UPDATE "Payments"."CheckoutSessions"
            SET "Status" = 'Expired', "ExpiredAt" = @expiredAt
            WHERE "Id" = @id;
            """, ("id", checkout!.SessionId), ("expiredAt", expiresAt));

        // Payment actually occurred inside [createdAt, expiresAt)
        var occurredInsideWindow = createdAt.AddMinutes(28);
        var invPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = env.ExternalAccountId,
                invoices = new[]
                {
                    new
                    {
                        invoice_id = invoiceId,
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = 29.5,
                        currency = "USD",
                        payment_result = "exact",
                        account_id = env.ExternalAccountId,
                        order_id = checkout.SessionId.ToString("D"),
                        payment = new
                        {
                            transaction_id = long.Parse(txnId),
                            amount = 29.5,
                            currency = "USD",
                            occurred_at = new DateTimeOffset(occurredInsideWindow, TimeSpan.Zero)
                        }
                    }
                }
            }
        }));

        using var anonClient = _factory.CreateClient();
        var webhookRes = await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/invoice",
            $"sc-late-{Guid.NewGuid():N}", invPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue);
        webhookRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await webhookRes.Content.ReadFromJsonAsync<IngestDto>();

        await WaitUntilAsync(async () =>
            await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", ingest!.EventId)) == "Processed",
            timeout: TimeSpan.FromSeconds(20));

        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", checkout.SessionId))).Should().Be("Completed");
        (await ScalarSqlAsync<decimal>(
            "SELECT \"SettlementAmount\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@id;",
            ("id", checkout.SessionId))).Should().Be(29.50m);
    }

    [Fact]
    public async Task Timeout_retains_pending_session_for_idempotent_retry_and_expired_invoice_rolls_forward()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 50000m);

        // 1. First checkout hits 502 twice -> exhausts 1 retry, keeps Pending session with ExternalCheckoutId = null
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(502)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"UPSTREAM_UNAVAILABLE","message":"down","data":null}"""));

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        var failedRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        failedRes.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var pendingId = await ScalarSqlAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"UserId\"=@u AND \"ProductId\"=@p AND \"Status\"='Pending';",
            ("u", env.StudentId), ("p", env.ProductId));
        var extBefore = await NullableStringSqlAsync(
            "SELECT \"ExternalCheckoutId\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", pendingId));
        extBefore.Should().BeNull();

        // 2. Retry succeeds and reuses the SAME CheckoutSessionId + Idempotency-Key + payment_note
        _factory.WireMock.Reset();
        var oldInvoiceId = $"inv_old_{Guid.NewGuid():N}";
        string? seenIdempotencyKey = null;
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                seenIdempotencyKey = req.Headers!["Idempotency-Key"].First();
                return new WireMock.ResponseMessage
                {
                    StatusCode = 201,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
                    BodyData = new WireMock.Util.BodyData
                    {
                        DetectedBodyType = WireMock.Types.BodyType.String,
                        BodyAsString = JsonSerializer.Serialize(new
                        {
                            status = "success",
                            code = "SUCCESS",
                            message = "ok",
                            data = new
                            {
                                invoice_id = oldInvoiceId,
                                status = "pending",
                                active = true,
                                created_at = DateTimeOffset.UtcNow,
                                expires_at = DateTimeOffset.UtcNow.AddMinutes(30),
                                amount = "50000",
                                currency = "SYP",
                                payment_note = ShamCashPaymentNoteGenerator.Generate(
                                    RealShamCashPaymentsApiFactory.NoteHmacSecretValue, pendingId),
                                receiver_address = "addr",
                                receiver_name = "Academy",
                                account_id = env.ExternalAccountId,
                                order_id = pendingId.ToString("D"),
                                payment_url = $"https://shamcash-api.com/pay/{oldInvoiceId}"
                            }
                        })
                    }
                };
            }));

        var recoveredRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        recoveredRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var recovered = await recoveredRes.Content.ReadFromJsonAsync<CheckoutDto>();
        recovered!.SessionId.Should().Be(pendingId);
        seenIdempotencyKey.Should().Be(pendingId.ToString("D"));

        // 3. Now GET /invoices/{oldInvoiceId} reports expired -> roll forward to fresh session + fresh invoice
        var freshInvoiceId = $"inv_fresh_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{oldInvoiceId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = oldInvoiceId,
                        status = "expired",
                        active = false,
                        created_at = DateTimeOffset.UtcNow.AddMinutes(-35),
                        expires_at = DateTimeOffset.UtcNow.AddMinutes(-5),
                        amount = "50000",
                        currency = "SYP",
                        account_id = env.ExternalAccountId,
                        order_id = pendingId.ToString("D"),
                        payment_url = $"https://shamcash-api.com/pay/{oldInvoiceId}"
                    }
                })));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = freshInvoiceId,
                        status = "pending",
                        active = true,
                        created_at = DateTimeOffset.UtcNow,
                        expires_at = DateTimeOffset.UtcNow.AddMinutes(30),
                        amount = "50000",
                        currency = "SYP",
                        payment_note = "AZ1-FRESHPAY12",
                        receiver_address = "addr",
                        receiver_name = "Academy",
                        account_id = env.ExternalAccountId,
                        payment_url = $"https://shamcash-api.com/pay/{freshInvoiceId}"
                    }
                })));

        var rolledRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        rolledRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var rolled = await rolledRes.Content.ReadFromJsonAsync<CheckoutDto>();
        rolled!.SessionId.Should().NotBe(pendingId);
        rolled.ExternalCheckoutId.Should().Be(freshInvoiceId);
        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", pendingId))).Should().Be("Expired");

        // 4. Definitive contract error (409 PAYMENT_NOTE_IN_USE) when ExternalCheckoutId is null expires wedged Pending session
        _factory.WireMock.Reset();
        var envContract = await ProvisionAcademyAndRoutesAsync("SYP", 30000m);
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(409)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"PAYMENT_NOTE_IN_USE","message":"note already active","data":null}"""));

        using var contractStudent = CreateClient(envContract.StudentId, envContract.TenantId);
        var rejectedRes = await contractStudent.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = envContract.ProductId,
            priceId = envContract.PriceId,
            providerCurrencyRouteId = envContract.RouteId
        });
        rejectedRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"CheckoutSessions\" WHERE \"UserId\"=@u AND \"ProductId\"=@p AND \"Status\"='Pending';",
            ("u", envContract.StudentId), ("p", envContract.ProductId))).Should().Be(0);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"CheckoutSessions\" WHERE \"UserId\"=@u AND \"ProductId\"=@p AND \"Status\"='Expired';",
            ("u", envContract.StudentId), ("p", envContract.ProductId))).Should().Be(1);
    }

    [Fact]
    public async Task Resilience_handles_502_retry_429_retry_after_and_401_secret_cache_bypass()
    {
        var env1 = await ProvisionAcademyAndRoutesAsync("USD", 15m);
        _factory.Secrets.Rotate(RealShamCashPaymentsApiFactory.ConfiguredShamCashSecretName, "rotated-api-token");

        // Flow 1: 401 on stale cached token -> bypasses cache to rotated-api-token -> 502 once (1 Polly retry) -> 201
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .InScenario("resilience-auth-502")
            .WillSetStateTo("after-401")
            .RespondWith(Response.Create()
                .WithStatusCode(401)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"AUTH_INVALID","message":"stale token","data":null}"""));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost()
                .WithHeader("Authorization", "Bearer rotated-api-token"))
            .InScenario("resilience-auth-502")
            .WhenStateIs("after-401")
            .WillSetStateTo("after-502")
            .RespondWith(Response.Create()
                .WithStatusCode(502)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"FETCH_FAILED","message":"transient","data":null}"""));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost()
                .WithHeader("Authorization", "Bearer rotated-api-token"))
            .InScenario("resilience-auth-502")
            .WhenStateIs("after-502")
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = "inv_resilient_ok",
                        status = "pending",
                        active = true,
                        created_at = DateTimeOffset.UtcNow,
                        expires_at = DateTimeOffset.UtcNow.AddMinutes(30),
                        amount = "15",
                        currency = "USD",
                        receiver_address = "addr",
                        receiver_name = "Academy",
                        account_id = env1.ExternalAccountId,
                        payment_url = "https://shamcash-api.com/pay/inv_resilient_ok"
                    }
                })));

        using var studentClient1 = CreateClient(env1.StudentId, env1.TenantId);
        var res1 = await studentClient1.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env1.ProductId,
            priceId = env1.PriceId,
            providerCurrencyRouteId = env1.RouteId
        });

        res1.StatusCode.Should().Be(HttpStatusCode.OK);
        var body1 = await res1.Content.ReadFromJsonAsync<CheckoutDto>();
        body1!.ExternalCheckoutId.Should().Be("inv_resilient_ok");
        _factory.Secrets.BypassCalls.Should().Be(1);

        // Flow 2: 429 Retry-After: 1 on POST /v1/invoices -> waits 1s and succeeds on single retry
        _factory.WireMock.Reset();
        var env2 = await ProvisionAcademyAndRoutesAsync("USD", 20m);

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .InScenario("resilience-429")
            .WillSetStateTo("after-429")
            .RespondWith(Response.Create()
                .WithStatusCode(429)
                .WithHeader("Retry-After", "1")
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"RATE_LIMIT_EXCEEDED","message":"wait 1s","data":null}"""));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .InScenario("resilience-429")
            .WhenStateIs("after-429")
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = "inv_429_ok",
                        status = "pending",
                        active = true,
                        created_at = DateTimeOffset.UtcNow,
                        expires_at = DateTimeOffset.UtcNow.AddMinutes(30),
                        amount = "20",
                        currency = "USD",
                        receiver_address = "addr",
                        receiver_name = "Academy",
                        account_id = env2.ExternalAccountId,
                        payment_url = "https://shamcash-api.com/pay/inv_429_ok"
                    }
                })));

        using var studentClient2 = CreateClient(env2.StudentId, env2.TenantId);
        var res2 = await studentClient2.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env2.ProductId,
            priceId = env2.PriceId,
            providerCurrencyRouteId = env2.RouteId
        });

        res2.StatusCode.Should().Be(HttpStatusCode.OK);
        var body2 = await res2.Content.ReadFromJsonAsync<CheckoutDto>();
        body2!.ExternalCheckoutId.Should().Be("inv_429_ok");
    }

    [Fact]
    public async Task Invalid_stale_missing_webhook_signatures_return_401_with_no_db_write_and_redrive_repairs_failed_event()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 60000m);
        var now = DateTime.UtcNow;
        var invoiceId = $"inv_redrive_{Guid.NewGuid():N}";
        var txnId = Random.Shared.NextInt64(100_000_000, 999_999_999).ToString();

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(201)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = invoiceId,
                        status = "pending",
                        active = true,
                        created_at = new DateTimeOffset(now, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                        amount = "60000",
                        currency = "SYP",
                        receiver_address = "addr",
                        receiver_name = "Academy",
                        account_id = env.ExternalAccountId,
                        payment_url = $"https://shamcash-api.com/pay/{invoiceId}"
                    }
                })));

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        var checkout = await (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).Content.ReadFromJsonAsync<CheckoutDto>();

        var note = ShamCashPaymentNoteGenerator.Generate(
            RealShamCashPaymentsApiFactory.NoteHmacSecretValue, checkout!.SessionId);
        var validPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = env.ExternalAccountId,
                transactions = new[]
                {
                    new
                    {
                        transaction_id = txnId,
                        direction = "incoming",
                        amount = "60000",
                        currency = "SYP",
                        payment_note = note,
                        peer_address = "payer",
                        occurred_at = new DateTimeOffset(now.AddMinutes(1), TimeSpan.Zero)
                    }
                }
            }
        }));

        var beforeWebhookCount = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"WebhookEvents\";");

        using var anonClient = _factory.CreateClient();
        // Missing Event-ID -> 401
        var noEventIdReq = new HttpRequestMessage(HttpMethod.Post, "/payments/webhooks/sham-cash/transactions")
        {
            Content = new ByteArrayContent(validPayload)
        };
        noEventIdReq.Headers.TryAddWithoutValidation("X-ShamCash-Signature",
            Sign(now, validPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue));
        (await anonClient.SendAsync(noEventIdReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Stale signature (>300s) -> 401
        (await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/transactions",
            "evt-stale", validPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue, now.AddSeconds(-350)))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Wrong secret -> 401
        (await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/transactions",
            "evt-bad-sig", validPayload, "wrong-secret", now))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"WebhookEvents\";"))
            .Should().Be(beforeWebhookCount, "rejected webhooks must never write to WebhookEvents");

        // Now ingest valid /transactions webhook while GET /invoices/{invoiceId} returns 502 -> marks Failed
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{invoiceId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(502)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"status":"error","code":"UPSTREAM_UNAVAILABLE","message":"down","data":null}"""));

        var validRes = await PostSignedWebhookAsync(anonClient, "/payments/webhooks/sham-cash/transactions",
            $"evt-redrive-{Guid.NewGuid():N}", validPayload, RealShamCashPaymentsApiFactory.WebhookSecretValue, now);
        validRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await validRes.Content.ReadFromJsonAsync<IngestDto>();

        await WaitUntilAsync(async () =>
            await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", ingest!.EventId)) == "Failed",
            timeout: TimeSpan.FromSeconds(20));

        // Now upstream recovers; operator calls POST /payments/webhooks/{eventId}/redrive
        _factory.WireMock.Reset();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{invoiceId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = invoiceId,
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(now, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                        amount = "60000",
                        currency = "SYP",
                        payment_result = "exact",
                        account_id = env.ExternalAccountId,
                        order_id = checkout.SessionId.ToString("D"),
                        payment = new
                        {
                            transaction_id = txnId,
                            amount = "60000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(now.AddMinutes(1), TimeSpan.Zero)
                        }
                    }
                })));

        using var adminClient = CreateClient(env.AdminId, env.TenantId, authMethod: "Principal");
        var redriveRes = await adminClient.PostAsJsonAsync($"/payments/webhooks/{ingest!.EventId}/redrive", new { });
        redriveRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var redriveBody = await redriveRes.Content.ReadFromJsonAsync<RedriveDto>();
        redriveBody!.Enqueued.Should().BeTrue();

        await WaitUntilAsync(async () =>
            await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", ingest.EventId)) == "Processed",
            timeout: TimeSpan.FromSeconds(20));

        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", checkout.SessionId))).Should().Be(1);
    }

    private async Task<SeedEnv> ProvisionAcademyAndRoutesAsync(string currency, decimal amount)
    {
        var tenantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var externalAccountId = $"acc_{accountId:N}";
        var now = DateTime.UtcNow.AddTicks(-(DateTime.UtcNow.Ticks % TimeSpan.TicksPerMicrosecond));

        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@id,@tenant,'CoursePlan',@plan,@course,@arn,'ShamCash Course Plan','Available',1,@now);
            """,
            ("id", productId), ("tenant", tenantId), ("plan", planId), ("course", courseId),
            ("arn", $"az:course:{tenantId:D}:course/{courseId:D}/plan/{planId:D}"), ("now", now));

        using var adminClient = CreateClient(adminId, tenantId, authMethod: "Principal");

        var acctRes = await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        });
        acctRes.StatusCode.Should().Be(HttpStatusCode.Created);
        _createdAccountIds.Add(accountId);

        var routeRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = currency,
            settlementCurrency = currency,
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        routeRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var settingsRes = await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        });
        settingsRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount,
            currency
        });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var price = await priceRes.Content.ReadFromJsonAsync<PriceDto>();

        return new SeedEnv(tenantId, adminId, studentId, productId, price!.PriceId, accountId, routeId, externalAccountId);
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod = "TenantUser")
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString("D"));
        return client;
    }

    private static async Task<HttpResponseMessage> PostSignedWebhookAsync(
        HttpClient client,
        string path,
        string eventId,
        byte[] rawBody,
        string secret,
        DateTime? timestampUtc = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(rawBody)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-ShamCash-Event-ID", eventId);
        request.Headers.TryAddWithoutValidation("X-ShamCash-Signature", Sign(timestampUtc ?? DateTime.UtcNow, rawBody, secret));
        return await client.SendAsync(request);
    }

    private static string Sign(DateTime timestampUtc, byte[] rawBody, string secret)
    {
        var unix = new DateTimeOffset(timestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var prefix = Encoding.UTF8.GetBytes($"{unix}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"t={unix},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private async Task WaitUntilWebhookAsync(Guid eventId, string expectedOutcome, TimeSpan timeout, string? extraContext = null)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await NullableStringSqlAsync(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", eventId));
            if (outcome == expectedOutcome)
                return;
            await Task.Delay(200);
        }

        var finalOutcome = await NullableStringSqlAsync(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", eventId));
        var outboxMsgs = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"OutboxMessage\";");
        var outboxStates = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"OutboxState\";");
        var inboxStates = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"InboxState\";");
        finalOutcome.Should().Be(expectedOutcome,
            $"OutboxMessage={outboxMsgs}, OutboxState={outboxStates}, InboxState={inboxStates}, ConsumeEvents=[{string.Join(" | ", _factory.ConsumeEvents)}], {extraContext}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(200);
        }

        (await condition()).Should().BeTrue($"condition was not met within {timeout}");
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarSqlAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private async Task<string?> NullableStringSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? null : (string)result;
    }

    private sealed record SeedEnv(
        Guid TenantId,
        Guid AdminId,
        Guid StudentId,
        Guid ProductId,
        Guid PriceId,
        Guid AccountId,
        Guid RouteId,
        string ExternalAccountId);

    private sealed record PriceDto(Guid PriceId, Guid ProductId, decimal Amount, string Currency);
    private sealed record CheckoutMetadataDto(string? PaymentNote, string? ReceiverAddress, string? ReceiverName);
    private sealed record CheckoutDto(
        Guid SessionId,
        Guid TenantId,
        Guid UserId,
        Guid ProductId,
        Guid PriceId,
        Guid ProviderCurrencyRouteId,
        string Status,
        string? ExternalCheckoutId,
        DateTime CreatedAt,
        string HostedUrl,
        DateTime? ExpiresAt,
        CheckoutMetadataDto Metadata);

    private sealed record IngestDto(Guid EventId, bool IsNew);
    private sealed record RedriveDto(Guid EventId, bool Enqueued);
}
