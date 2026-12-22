using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class PaymentsErrorContractTests(PaymentsApiFactory factory) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        using var _ = factory.CreateClient();
        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Provider_account_and_route_conflicts_return_409_and_empty_body_disable_returns_204()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        using var adminClient = CreateClient(adminUserId, tenantId, authMethod: "Principal");

        var accountId = Guid.NewGuid();
        var externalAccountId = $"acct-http-d4-{accountId:N}";
        var createPayload = new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = "shamcash/test/webhook-key"
        };

        var createFirst = await adminClient.PostAsJsonAsync("/payments/provider-accounts", createPayload);
        createFirst.StatusCode.Should().Be(HttpStatusCode.Created);

        // 1. Duplicate provider account -> 409 ProviderAccount.AlreadyExists (no stack/header echo)
        var duplicateAccountRequest = new HttpRequestMessage(HttpMethod.Post, "/payments/provider-accounts")
        {
            Content = JsonContent.Create(new
            {
                id = Guid.NewGuid(),
                providerName = "sham-cash",
                environment = "Test",
                externalAccountId,
                status = "Active",
                credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
                webhookSecretName = "shamcash/test/webhook-key"
            })
        };
        duplicateAccountRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "qa-sentinel-dup-token");
        var duplicateAccount = await adminClient.SendAsync(duplicateAccountRequest);
        duplicateAccount.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var dupAccountBody = await duplicateAccount.Content.ReadAsStringAsync();
        dupAccountBody.Should().Contain("ProviderAccount.AlreadyExists");
        dupAccountBody.Should().NotContain("qa-sentinel-dup-token");
        dupAccountBody.Should().NotContain("PostgresException");

        // Create USD Exact route
        var routeId = Guid.NewGuid();
        var createRoute = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        createRoute.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Duplicate route (new RouteId, same IntegrationCurrency) -> 409 ProviderCurrencyRoute.AlreadyExists
        var duplicateRoute = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = Guid.NewGuid(),
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        duplicateRoute.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await duplicateRoute.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.AlreadyExists");

        // 3. Immutable route identity update (same RouteId, changed PresentmentMode) -> 409 ProviderCurrencyRoute.IdentityImmutable
        var immutableUpdate = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        immutableUpdate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await immutableUpdate.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.IdentityImmutable");

        // 4. Disable route with empty body and NO Content-Type header -> 204 No Content
        using var disableRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/payments/provider-accounts/{accountId}/routes/{routeId}/disable")
        {
            Content = null
        };
        var disableResponse = await adminClient.SendAsync(disableRequest);
        disableResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Theory]
    [InlineData("*/*")]
    [InlineData("text/html")]
    [InlineData("application/json")]
    public async Task Forced_unhandled_exception_under_Development_returns_problem_details_with_traceId_and_no_leaks(
        string acceptHeader)
    {
        const string secretSentinelToken = "qa-sentinel-bearer-token-9f8e7d";
        const string internalExceptionMessage = "INTERNAL_DB_SECRET_LEAK_SENTINEL";

        using var throwingFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Testing:BypassIAM", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPolicyEvaluatorService>();
                services.AddScoped<IPolicyEvaluatorService>(_ =>
                    new ThrowingPolicyEvaluatorService(internalExceptionMessage));
            });
        });

        using var client = throwingFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-TenantId", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/payments/provider-accounts")
        {
            Content = JsonContent.Create(new { })
        };
        request.Headers.Accept.ParseAdd(acceptHeader);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretSentinelToken);

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json",
            $"Expected RFC 7807 problem+json for Accept={acceptHeader}, but body was: {body}");

        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("status").GetInt32().Should().Be(500);
        json.RootElement.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
        json.RootElement.TryGetProperty("traceId", out var traceIdProp).Should().BeTrue(
            $"Expected traceId in ProblemDetails body for Accept={acceptHeader}: {body}");
        traceIdProp.GetString().Should().NotBeNullOrWhiteSpace();

        body.Should().NotContain(internalExceptionMessage);
        body.Should().NotContain(secretSentinelToken);
        body.Should().NotContain("Authorization");
        body.Should().NotContain("HEADERS");
        body.Should().NotContain("DeveloperExceptionPage");
        body.Should().NotContain("at AlphaZero.");
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        return client;
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(factory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class ThrowingPolicyEvaluatorService(string message) : IPolicyEvaluatorService
    {
        public Task<ErrorOr<Success>> Authorize(AuthorizationContext context) =>
            throw new InvalidOperationException(message);
    }
}
