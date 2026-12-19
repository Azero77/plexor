using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Queries;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class PaymentsHttpEndToEndTests(PaymentsApiFactory factory) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        factory.ShamCashCheckoutProvider.Requests.Clear();
        factory.ShamCashCheckoutProvider.CustomHandler = null;

        // Ensure host is built and migrations have completed
        using var _ = factory.CreateClient();

        // Enable sham-cash (registered in PaymentsApiFactory) and keep stripe disabled
        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Full_configuration_catalog_and_checkout_intent_flow_succeeds_end_to_end()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var otherStudentId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        await SeedProductAsync(productId, tenantId, courseId, planId, "Clean Architecture Plan", now);

        using var adminClient = CreateClient(adminUserId, tenantId, authMethod: "Principal");
        using var studentClient = CreateClient(studentId, tenantId);
        using var otherStudentClient = CreateClient(otherStudentId, tenantId);
        using var otherTenantAdminClient = CreateClient(adminUserId, otherTenantId, authMethod: "Principal");

        // 1. Configure ShamCash Provider Account (without impossible pre-account Ledger check)
        var accountId = Guid.NewGuid();
        var createAccountRes = await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = $"sc-wallet-{accountId:N}",
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = "shamcash/test/webhook-key"
        });
        createAccountRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var accountDto = await createAccountRes.Content.ReadFromJsonAsync<ProviderAccountDto>();
        accountDto!.Id.Should().Be(accountId);
        accountDto.CredentialSecretName.Should().Be(PaymentsApiFactory.ConfiguredShamCashSecretName);

        // 2. Configure currency routes: unsupported EUR fails, supported SYP + USD succeed & provision 4 Ledger accounts each
        var eurRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            integrationCurrency = "EUR",
            settlementCurrency = "EUR",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        eurRes.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var sypRouteId = Guid.NewGuid();
        var sypRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = sypRouteId,
            integrationCurrency = "SYP",
            settlementCurrency = "SYP",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        sypRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var usdRouteId = Guid.NewGuid();
        var usdRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = usdRouteId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        usdRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // Disable USD route and verify GET /payments/providers never leaks secret values
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes/{usdRouteId}/disable", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var providersRes = await adminClient.GetAsync("/payments/providers");
        providersRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var providersBody = await providersRes.Content.ReadAsStringAsync();
        providersBody.Should().NotContain(PaymentsApiFactory.ConfiguredShamCashSecretValue);
        var catalog = await providersRes.Content.ReadFromJsonAsync<PaymentProvidersCatalog>();
        catalog!.Providers.Should().ContainSingle(p => p.Name == "sham-cash" && p.AdapterRegistered);
        catalog.Providers.Should().ContainSingle(p => p.Name == "stripe" && p.AdapterRegistered);

        // 3. Status patch round-trip (Degraded -> Active)
        (await adminClient.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}/status", new { status = "Degraded" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await adminClient.PatchAsJsonAsync($"/payments/provider-accounts/{accountId}/status", new { status = "Active" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Enable Academy Payment Settings -> ensures AcademyPayable for SYP
        var settingsRes = await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        });
        settingsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var getSettingsRes = await adminClient.GetAsync($"/payments/settings/{tenantId}");
        getSettingsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await getSettingsRes.Content.ReadFromJsonAsync<AcademyPaymentSettingsDto>())!.OnlineSellingEnabled.Should().BeTrue();

        // 5. Catalog products + create/archive immutable prices + cross-tenant isolation
        var oldPriceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 50000m,
            currency = "SYP"
        });
        oldPriceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var oldPrice = await oldPriceRes.Content.ReadFromJsonAsync<PriceDto>();

        // Another tenant cannot archive this tenant's price
        (await otherTenantAdminClient.PostAsJsonAsync($"/payments/prices/{oldPrice!.PriceId}/archive", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await adminClient.PostAsJsonAsync($"/payments/prices/{oldPrice.PriceId}/archive", new { }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var activePriceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 75000m,
            currency = "SYP"
        });
        activePriceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var activePrice = await activePriceRes.Content.ReadFromJsonAsync<PriceDto>();

        var productsRes = await adminClient.GetAsync("/payments/products");
        productsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var productPage = await productsRes.Content.ReadFromJsonAsync<ProductCatalogPage>();
        productPage!.Items.Should().ContainSingle().Which.Prices.Should().HaveCount(2);

        // 6. Student checks available methods and initiates Checkout Session (idempotent + transient HostedUrl)
        var methodsRes = await studentClient.GetAsync(
            $"/payments/checkout/methods?productId={productId}&priceId={activePrice!.PriceId}");
        methodsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var methodsBody = await methodsRes.Content.ReadFromJsonAsync<MethodsDto>();
        methodsBody!.HasActiveEnrollment.Should().BeFalse();
        methodsBody.Methods.Should().ContainSingle().Which.ProviderCurrencyRouteId.Should().Be(sypRouteId);

        var checkoutRes1 = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId = activePrice.PriceId,
            providerCurrencyRouteId = sypRouteId
        });
        checkoutRes1.StatusCode.Should().Be(HttpStatusCode.OK);
        var checkout1 = await checkoutRes1.Content.ReadFromJsonAsync<CheckoutSessionDto>();
        checkout1!.HostedUrl.Should().StartWith("https://shamcash.example/pay/");
        checkout1.Metadata.PaymentNote.Should().StartWith("AZ1-");
        checkout1.ExternalCheckoutId.Should().StartWith("sc-inv-");

        // Idempotent retry reuses the same Pending CheckoutSessionId
        var checkoutRes2 = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId = activePrice.PriceId,
            providerCurrencyRouteId = sypRouteId
        });
        checkoutRes2.StatusCode.Should().Be(HttpStatusCode.OK);
        var checkout2 = await checkoutRes2.Content.ReadFromJsonAsync<CheckoutSessionDto>();
        checkout2!.SessionId.Should().Be(checkout1.SessionId);

        // Expired-at-provider auto-refresh rolls forward to a fresh session
        var staleCall = true;
        factory.ShamCashCheckoutProvider.CustomHandler = req =>
        {
            if (staleCall)
            {
                staleCall = false;
                return new HostedCheckoutResult(
                    req.ExistingExternalCheckoutId ?? "sc-inv-stale",
                    "https://shamcash.example/pay/stale",
                    now.AddMinutes(-1),
                    new ProviderCheckoutMetadata("AZ1-STALE", req.ExternalAccountId, "AlphaZero Academy"),
                    IsExpiredAtProvider: true);
            }

            return new HostedCheckoutResult(
                $"sc-inv-refreshed-{req.CheckoutSessionId:N}",
                $"https://shamcash.example/pay/refreshed/{req.CheckoutSessionId:N}",
                now.AddMinutes(30),
                new ProviderCheckoutMetadata("AZ1-REFRESHED", req.ExternalAccountId, "AlphaZero Academy"));
        };

        var refreshedRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId = activePrice.PriceId,
            providerCurrencyRouteId = sypRouteId
        });
        refreshedRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshed = await refreshedRes.Content.ReadFromJsonAsync<CheckoutSessionDto>();
        refreshed!.SessionId.Should().NotBe(checkout1.SessionId);
        refreshed.Metadata.PaymentNote.Should().Be("AZ1-REFRESHED");
        factory.ShamCashCheckoutProvider.CustomHandler = null;
        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", checkout1.SessionId))).Should().Be("Expired");

        // Verify structural & payable Ledger accounts in PostgreSQL
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Currency\"='SYP' AND \"TenantId\" IS NULL;",
            ("p", accountId))).Should().Be(4);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"TenantId\"=@t AND \"Currency\"='SYP' AND \"Role\"='AcademyPayable';",
            ("p", accountId), ("t", tenantId))).Should().Be(1);

        // 7. Capture Purchase via PaymentsModule and verify Student Purchases endpoints + ownership isolation
        var module = factory.Services.GetRequiredService<IPaymentsModule>();
        var capture = await module.Send(new CapturePurchase(
            refreshed.SessionId,
            accountId,
            "sc-txn-e2e-1",
            "sc-pmt-e2e-1",
            refreshed.ExternalCheckoutId,
            75000m,
            "SYP",
            0m,
            75000m,
            "SYP",
            null,
            now,
            false));
        capture.IsError.Should().BeFalse();

        var purchasesRes = await studentClient.GetAsync("/payments/purchases");
        purchasesRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var purchases = await purchasesRes.Content.ReadFromJsonAsync<PurchasePage>();
        purchases!.Items.Should().ContainSingle().Which.PurchaseId.Should().Be(capture.Value.Purchase.Id);

        var purchaseDetailRes = await studentClient.GetAsync($"/payments/purchases/{capture.Value.Purchase.Id}");
        purchaseDetailRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await purchaseDetailRes.Content.ReadFromJsonAsync<PurchaseDetail>())!.SettlementAmount.Should().Be(75000m);

        // Other student in same tenant and student in different tenant cannot view Student A's purchase
        (await otherStudentClient.GetAsync($"/payments/purchases/{capture.Value.Purchase.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var otherTenantStudentClient = CreateClient(studentId, otherTenantId);
        (await otherTenantStudentClient.GetAsync($"/payments/purchases/{capture.Value.Purchase.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Checkout_fails_closed_before_creating_intent_when_provider_lacks_checkout_capability()
    {
        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var stripeAccountId = Guid.NewGuid();
        var stripeRouteId = Guid.NewGuid();
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        await SeedProductAsync(productId, tenantId, Guid.NewGuid(), Guid.NewGuid(), "Unadapted Plan", now);
        var prevConn1 = Environment.GetEnvironmentVariable("ConnectionStrings__alphazerodb");
        var prevConn2 = Environment.GetEnvironmentVariable("DatabaseSettings__ConnectionString");
        try
        {
            await ExecuteSqlAsync("""
                UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'stripe';
                INSERT INTO "Payments"."AcademyPaymentSettings" ("Id","TenantId","OnlineSellingEnabled","CommissionShare","CreatedAt")
                VALUES (@settings,@tenant,true,0.2000,@now);
                INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
                VALUES (@price,@tenant,@product,25.00,'USD',true,@actor,@now);
                INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES (@account,'stripe','Test',@extAcct,'Active','stripe/test/key','stripe/test/hook',@now);
                INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES (@route,@account,'USD','USD','Exact',true,14,0.10,120,false);
                """,
                ("settings", Guid.NewGuid()), ("tenant", tenantId), ("now", now),
                ("price", priceId), ("product", productId), ("actor", Guid.NewGuid()),
                ("account", stripeAccountId), ("extAcct", $"acct_no_checkout_{stripeAccountId:N}"),
                ("route", stripeRouteId));

            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", factory.DbConnectionString);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", factory.DbConnectionString);

            using var noCheckoutFactory = new MissingCheckoutCapabilityFactory();
            using var studentClient = noCheckoutFactory.CreateClient();
            studentClient.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
            studentClient.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
            studentClient.DefaultRequestHeaders.Add("X-Test-Auth-Method", "TenantUser");

            var response = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
            {
                productId,
                priceId,
                providerCurrencyRouteId = stripeRouteId
            });

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ScalarSqlAsync<long>(
                "SELECT count(*) FROM \"Payments\".\"CheckoutSessions\" WHERE \"TenantId\"=@t;",
                ("t", tenantId))).Should().Be(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", prevConn1);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", prevConn2);
            await ExecuteSqlAsync("UPDATE \"Payments\".\"PaymentProviders\" SET \"IsEnabled\" = false WHERE \"Name\" = 'stripe';");
        }
    }

    [Fact]
    public async Task Checkout_fails_closed_when_provider_secret_is_missing_and_never_persists_url()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        await SeedProductAsync(productId, tenantId, Guid.NewGuid(), Guid.NewGuid(), "Missing Secret Plan", now);

        using var adminClient = CreateClient(adminUserId, tenantId, authMethod: "Principal");
        using var studentClient = CreateClient(Guid.NewGuid(), tenantId);

        var accountId = Guid.NewGuid();
        await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = $"sc-missing-secret-{accountId:N}",
            status = "Active",
            credentialSecretName = "shamcash/test/does-not-exist",
            webhookSecretName = "shamcash/test/webhook-key"
        });
        var routeId = Guid.NewGuid();
        await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "SYP",
            settlementCurrency = "SYP",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        });
        await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.20m
        });
        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 10000m,
            currency = "SYP"
        });
        var price = await priceRes.Content.ReadFromJsonAsync<PriceDto>();

        var checkoutRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId = price!.PriceId,
            providerCurrencyRouteId = routeId
        });

        checkoutRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await checkoutRes.Content.ReadAsStringAsync();
        body.Should().Contain("Payments.SecretUnavailable");
        (await ScalarSqlAsync<string?>(
            "SELECT \"ExternalCheckoutId\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"TenantId\"=@t LIMIT 1;",
            ("t", tenantId)))
            .Should().BeNull();
    }

    [Fact]
    public async Task Host_startup_aborts_when_enabled_provider_in_database_lacks_registered_adapter()
    {
        await using var isolatedPg = new PostgreSqlBuilder()
            .WithImage("postgres:16.1-alpine3.19")
            .WithDatabase("payments_startup_abort_test")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
        await isolatedPg.StartAsync();

        var connStr = isolatedPg.GetConnectionString();
        await AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations.PaymentsSqlMigrationRunner.ApplyAsync(connStr);
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO \"Payments\".\"PaymentProviders\" (\"Name\",\"DisplayName\",\"IsEnabled\",\"CreatedAt\") VALUES ('synthetic-unadapted','Synthetic Unadapted',true,now());", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var prevConn1 = Environment.GetEnvironmentVariable("ConnectionStrings__alphazerodb");
        var prevConn2 = Environment.GetEnvironmentVariable("DatabaseSettings__ConnectionString");
        try
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connStr);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connStr);

            using var unadaptedFactory = new UnadaptedStartupFactory();
            var act = () => unadaptedFactory.CreateClient();
            act.Should().Throw<InvalidOperationException>()
                .WithMessage("*synthetic-unadapted*");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", prevConn1);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", prevConn2);
        }
    }

    private sealed class UnadaptedStartupFactory : PaymentsApiFactory
    {
        protected override bool OwnsDatabase => false;
        protected override bool RegisterFakeShamCashCheckout => false;
    }

    private sealed class MissingCheckoutCapabilityFactory : PaymentsApiFactory
    {
        protected override bool OwnsDatabase => false;

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                var checkoutDescriptors = services
                    .Where(d => d.ServiceType == typeof(ICheckoutProvider))
                    .ToArray();
                foreach (var d in checkoutDescriptors)
                    services.Remove(d);
            });
        }
    }

    private sealed class DisallowTestProvidersFactory : PaymentsApiFactory
    {
        protected override bool OwnsDatabase => false;

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Payments:Checkout:AllowTestProviders", "false");
        }
    }

    [Fact]
    public async Task Checkout_methods_reject_test_provider_routes_when_allow_test_providers_is_false()
    {
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var planId = Guid.NewGuid();

        await SeedProductAsync(productId, tenantId, courseId, planId, "Prod Guard Course Plan", now);

        var connStr = factory.DbConnectionString;
        var prevConn1 = Environment.GetEnvironmentVariable("ConnectionStrings__alphazerodb");
        var prevConn2 = Environment.GetEnvironmentVariable("DatabaseSettings__ConnectionString");
        try
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connStr);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connStr);

            using var guardedFactory = new DisallowTestProvidersFactory();
            using var adminClient = guardedFactory.CreateClient();
            adminClient.DefaultRequestHeaders.Add("X-Test-User-Id", adminId.ToString());
            adminClient.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
            adminClient.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");

            using var studentClient = guardedFactory.CreateClient();
            studentClient.DefaultRequestHeaders.Add("X-Test-User-Id", studentId.ToString());
            studentClient.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
            studentClient.DefaultRequestHeaders.Add("X-Test-Auth-Method", "TenantUser");

            var accountId = Guid.NewGuid();
            var accountRes = await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
            {
                id = accountId,
                providerName = "sham-cash",
                environment = "Test",
                externalAccountId = $"sc-guard-{accountId:N}",
                status = "Active",
                credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
                webhookSecretName = "shamcash/test/webhook-key"
            });
            accountRes.StatusCode.Should().Be(HttpStatusCode.Created);

            var routeRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
            {
                routeId = Guid.NewGuid(),
                integrationCurrency = "SYP",
                settlementCurrency = "SYP",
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
                amount = 75000m,
                currency = "SYP"
            });
            priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
            var price = await priceRes.Content.ReadFromJsonAsync<PriceDto>();

            var methodsRes = await studentClient.GetAsync(
                $"/payments/checkout/methods?productId={productId}&priceId={price!.PriceId}");
            methodsRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var body = await methodsRes.Content.ReadAsStringAsync();
            body.Should().Contain("Checkout.NoCompatibleRoute");
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", prevConn1);
            Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", prevConn2);
        }
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod = "TenantUser")
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        return client;
    }

    private Task SeedProductAsync(Guid productId, Guid tenantId, Guid courseId, Guid planId, string title, DateTime now) =>
        ExecuteSqlAsync("""
            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@id,@tenant,'CoursePlan',@plan,@course,@arn,@title,'Available',1,@now);
            """,
            ("id", productId), ("tenant", tenantId), ("plan", planId), ("course", courseId),
            ("arn", $"az:course:{tenantId:D}:course/{courseId:D}/plan/{planId:D}"),
            ("title", title), ("now", now));

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(factory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarSqlAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(factory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? default! : (T)result;
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));

    private sealed record PriceDto(Guid PriceId, Guid TenantId, Guid ProductId, decimal Amount, string Currency, bool IsActive, DateTime CreatedAt);
    private sealed record PaymentMethodDto(Guid ProviderCurrencyRouteId, string ProviderName, string IntegrationCurrency, string SettlementCurrency, string PresentmentMode);
    private sealed record MethodsDto(IReadOnlyList<PaymentMethodDto> Methods, bool HasActiveEnrollment);
    private sealed record CheckoutMetadataDto(string? PaymentNote, string? ReceiverAddress, string? ReceiverName);
    private sealed record CheckoutSessionDto(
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
}
