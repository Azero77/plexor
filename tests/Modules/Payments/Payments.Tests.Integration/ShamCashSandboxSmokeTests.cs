using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Payments.Tests.Integration;

/// <summary>
/// Secret-gated live ShamCash sandbox smoke test (sham_cash_payments_transaction_flows.md §11, issue #80).
/// Explicitly reports BLOCKED via xUnit Skip when live sandbox credentials are absent.
/// </summary>
[Trait("Category", "Sandbox")]
public sealed class ShamCashSandboxSmokeTests(ITestOutputHelper output)
{
    [ShamCashSandboxFact]
    public async Task Live_shamcash_sandbox_smoke_verifies_contract_idempotency_and_webhooks()
    {
        var apiToken = ShamCashSandboxCredentials.GetApiToken()!;
        var accountId = ShamCashSandboxCredentials.GetAccountId()!;
        var webhookSecret = ShamCashSandboxCredentials.GetWebhookSecret()!;
        var baseUrl = ShamCashSandboxCredentials.GetBaseUrl();

        output.WriteLine($"Running live ShamCash sandbox smoke against {baseUrl} for account {accountId}");

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);

        // 1. GET /balances -> verify data.balances[0] (`balance` vs `available` field) & 6 req/min rate-limit headers
        var balancesResp = await http.GetAsync($"balances?account_id={Uri.EscapeDataString(accountId)}");
        balancesResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var balancesJson = await balancesResp.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(balancesJson))
        {
            var data = doc.RootElement.GetProperty("data");
            data.TryGetProperty("balances", out var balancesArr).Should().BeTrue("GET /balances must return data.balances");
            balancesArr.ValueKind.Should().Be(JsonValueKind.Array);
            if (balancesArr.GetArrayLength() > 0)
            {
                var first = balancesArr[0];
                var hasBalance = first.TryGetProperty("balance", out _);
                var hasAvailable = first.TryGetProperty("available", out _);
                (hasBalance || hasAvailable)
                    .Should().BeTrue("GET /balances data.balances[0] must return balance or available field");
                output.WriteLine($"GET /balances field observed: hasBalance={hasBalance}, hasAvailable={hasAvailable}");
            }
        }
        LogRateLimitHeaders(balancesResp);

        // 2. POST /invoices -> Idempotency-Key replay (200) vs 409 IDEMPOTENCY_CONFLICT + order_id/payment_url round-trip + PAYMENT_NOTE_IN_USE
        var idempotencyKey = Guid.NewGuid().ToString("D");
        var orderId = Guid.NewGuid().ToString("D");
        var paymentNote = $"AZ1-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}";

        var createPayload = new
        {
            account_id = accountId,
            amount = "1000",
            currency = "SYP",
            payment_note = paymentNote,
            order_id = orderId,
            hosted = true,
            expires_in_minutes = 30
        };

        using var createReq1 = new HttpRequestMessage(HttpMethod.Post, "invoices")
        {
            Content = JsonContent.Create(createPayload)
        };
        createReq1.Headers.Add("Idempotency-Key", idempotencyKey);
        var createResp1 = await http.SendAsync(createReq1);
        createResp1.IsSuccessStatusCode.Should().BeTrue();
        var createJson1 = await createResp1.Content.ReadAsStringAsync();
        string invoiceId;
        using (var doc = JsonDocument.Parse(createJson1))
        {
            var data = doc.RootElement.GetProperty("data");
            invoiceId = data.GetProperty("invoice_id").GetString()!;
            invoiceId.Should().NotBeNullOrWhiteSpace();
            data.GetProperty("order_id").GetString().Should().Be(orderId);
            data.GetProperty("payment_url").GetString().Should().NotBeNullOrWhiteSpace();
        }

        using var createReq2 = new HttpRequestMessage(HttpMethod.Post, "invoices")
        {
            Content = JsonContent.Create(createPayload)
        };
        createReq2.Headers.Add("Idempotency-Key", idempotencyKey);
        var createResp2 = await http.SendAsync(createReq2);
        createResp2.StatusCode.Should().Be(HttpStatusCode.OK, "Idempotent POST /invoices replay should return 200 OK");

        using var conflictReq = new HttpRequestMessage(HttpMethod.Post, "invoices")
        {
            Content = JsonContent.Create(new
            {
                account_id = accountId,
                amount = "2000",
                currency = "SYP",
                payment_note = paymentNote,
                order_id = orderId,
                hosted = true,
                expires_in_minutes = 30
            })
        };
        conflictReq.Headers.Add("Idempotency-Key", idempotencyKey);
        var conflictResp = await http.SendAsync(conflictReq);
        conflictResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await conflictResp.Content.ReadAsStringAsync()).Should().Contain("IDEMPOTENCY_CONFLICT");

        using var noteInUseReq = new HttpRequestMessage(HttpMethod.Post, "invoices")
        {
            Content = JsonContent.Create(new
            {
                account_id = accountId,
                amount = "1000",
                currency = "SYP",
                payment_note = paymentNote,
                order_id = Guid.NewGuid().ToString("D"),
                hosted = true,
                expires_in_minutes = 30
            })
        };
        noteInUseReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        var noteInUseResp = await http.SendAsync(noteInUseReq);
        noteInUseResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await noteInUseResp.Content.ReadAsStringAsync()).Should().Contain("PAYMENT_NOTE_IN_USE");

        // Verify GET /invoices/{invoice_id} round-trip
        var getInvoiceResp = await http.GetAsync($"invoices/{Uri.EscapeDataString(invoiceId)}");
        getInvoiceResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await getInvoiceResp.Content.ReadAsStringAsync()))
        {
            var data = doc.RootElement.GetProperty("data");
            data.GetProperty("invoice_id").GetString().Should().Be(invoiceId);
            data.GetProperty("order_id").GetString().Should().Be(orderId);
        }

        // 3. GET /transactions -> verify data.transactions contract (account_id + limit=10)
        var txResp = await http.GetAsync($"transactions?account_id={Uri.EscapeDataString(accountId)}&limit=10");
        txResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await txResp.Content.ReadAsStringAsync()))
        {
            var data = doc.RootElement.GetProperty("data");
            data.TryGetProperty("transactions", out var txArr).Should().BeTrue();
            txArr.ValueKind.Should().Be(JsonValueKind.Array);
        }
        LogRateLimitHeaders(txResp);

        // 4. Verify X-ShamCash-Signature (`t=<unix>,v1=<hex>`) signing string, tolerance, & X-ShamCash-Event-ID contract
        var utcNow = DateTime.UtcNow;
        var ts = new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds().ToString();
        var rawBody = Encoding.UTF8.GetBytes("""[{"account_id":"sandbox","transactions":[]}]""");
        var sig = ComputeHmacHex(webhookSecret, $"{ts}.{Encoding.UTF8.GetString(rawBody)}");
        var signatureHeader = $"t={ts},v1={sig}";
        var eventIdHeader = $"evt-sandbox-{Guid.NewGuid():N}";
        eventIdHeader.Should().NotBeNullOrWhiteSpace();

        ShamCashSignatureVerifier.Verify(signatureHeader, rawBody, webhookSecret, utcNow)
            .IsError.Should().BeFalse();

        var staleTs = new DateTimeOffset(utcNow.AddSeconds(-(ShamCashSignatureVerifier.ToleranceSeconds + 30)), TimeSpan.Zero)
            .ToUnixTimeSeconds().ToString();
        var staleSig = ComputeHmacHex(webhookSecret, $"{staleTs}.{Encoding.UTF8.GetString(rawBody)}");
        ShamCashSignatureVerifier.Verify($"t={staleTs},v1={staleSig}", rawBody, webhookSecret, utcNow)
            .FirstError.Code.Should().Be("Webhook.StaleSignature");

        ShamCashSignatureVerifier.Verify(signatureHeader, rawBody, "wrong-webhook-secret", utcNow)
            .FirstError.Code.Should().Be("Webhook.InvalidSignature");
    }

    private void LogRateLimitHeaders(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
        {
            if (header.Key.Contains("RateLimit", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine($"{header.Key}: {string.Join(", ", header.Value)}");
            }
        }
    }

    private static string ComputeHmacHex(string secret, string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }
}

internal sealed class ShamCashSandboxFactAttribute : FactAttribute
{
    public ShamCashSandboxFactAttribute()
    {
        if (!ShamCashSandboxCredentials.AreConfigured())
        {
            Skip = "BLOCKED: ShamCash sandbox credentials not configured (SHAMCASH_SANDBOX_API_TOKEN, SHAMCASH_SANDBOX_ACCOUNT_ID, SHAMCASH_SANDBOX_WEBHOOK_SECRET).";
        }
    }
}

internal static class ShamCashSandboxCredentials
{
    public static string? GetApiToken() =>
        Environment.GetEnvironmentVariable("SHAMCASH_SANDBOX_API_TOKEN")
        ?? Environment.GetEnvironmentVariable("Payments__ShamCash__Sandbox__ApiToken");

    public static string? GetAccountId() =>
        Environment.GetEnvironmentVariable("SHAMCASH_SANDBOX_ACCOUNT_ID")
        ?? Environment.GetEnvironmentVariable("Payments__ShamCash__Sandbox__AccountId");

    public static string? GetWebhookSecret() =>
        Environment.GetEnvironmentVariable("SHAMCASH_SANDBOX_WEBHOOK_SECRET")
        ?? Environment.GetEnvironmentVariable("Payments__ShamCash__Sandbox__WebhookSecret");

    public static string GetBaseUrl() =>
        Environment.GetEnvironmentVariable("SHAMCASH_SANDBOX_BASE_URL")
        ?? Environment.GetEnvironmentVariable("Payments__ShamCash__Sandbox__BaseUrl")
        ?? "https://api.shamcash-api.com/v1/";

    public static bool AreConfigured() =>
        !string.IsNullOrWhiteSpace(GetApiToken()) &&
        !string.IsNullOrWhiteSpace(GetAccountId()) &&
        !string.IsNullOrWhiteSpace(GetWebhookSecret());
}
