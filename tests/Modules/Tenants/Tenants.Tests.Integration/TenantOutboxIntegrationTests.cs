using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Presentation.Endpoints.CreateTenant;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Application;
using Autofac;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public sealed class TenantOutboxIntegrationTests(TenantsApiFactory sharedFactory)
{
    private sealed record OutboxRow(string MessageType, string Body);

    private sealed class OutboxDeliveryDisabledFactory : TenantsApiFactory
    {
        protected override bool OwnsDatabase => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                var toRemove = services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                        && d.ImplementationType == typeof(BusOutboxDeliveryService<AppDbContext>))
                    .ToList();

                foreach (var descriptor in toRemove)
                {
                    services.Remove(descriptor);
                }
            });
        }
    }

    [Fact]
    public async Task LifecycleEndpoints_PersistOutboxMessagesOnCommit()
    {
        await using var factory = new OutboxDeliveryDisabledFactory();
        using var client = factory.CreateClient();
        var subdomain = $"outbox-{Guid.NewGuid():N}"[..20];

        var createResponse = await client.PostAsJsonAsync("/tenants", new
        {
            name = "Outbox Academy",
            subdomain,
            primaryColor = "#1E3A8A",
            secondaryColor = "#F59E0B"
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenantId = (await createResponse.Content.ReadFromJsonAsync<CreateTenantResponse>())!.Id;

        var updateResponse = await client.PutAsJsonAsync($"/tenants/{tenantId}", new
        {
            name = "Outbox Academy Updated",
            primaryColor = "#0EA5E9",
            secondaryColor = "#F97316",
            logoUrl = "https://cdn.example.com/logo.png",
            darkModeLogoUrl = "https://cdn.example.com/logo-dark.png",
            faviconUrl = "https://cdn.example.com/favicon.ico"
        });
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PatchAsync($"/tenants/{tenantId}/suspend", content: null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PatchAsync($"/tenants/{tenantId}/activate", content: null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PatchAsync($"/tenants/{tenantId}/deactivate", content: null))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rows = await GetOutboxMessagesForTenantAsync(factory.Services, tenantId);

        AssertOutboxMessage(rows, "TenantCreatedIntegrationEvent", message =>
        {
            message.GetProperty("eventId").GetGuid().Should().NotBeEmpty();
            message.GetProperty("tenantId").GetGuid().Should().Be(tenantId);
            message.GetProperty("name").GetString().Should().Be("Outbox Academy");
            message.GetProperty("subdomain").GetString().Should().Be(subdomain);
            message.GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        });

        AssertOutboxMessage(rows, "TenantBrandingUpdatedIntegrationEvent", message =>
        {
            message.GetProperty("eventId").GetGuid().Should().NotBeEmpty();
            message.GetProperty("tenantId").GetGuid().Should().Be(tenantId);
            message.GetProperty("subdomain").GetString().Should().Be(subdomain);
            message.GetProperty("primaryColor").GetString().Should().Be("#0EA5E9");
            message.GetProperty("secondaryColor").GetString().Should().Be("#F97316");
            message.GetProperty("logoUrl").GetString().Should().Be("https://cdn.example.com/logo.png");
            message.GetProperty("darkModeLogoUrl").GetString().Should().Be("https://cdn.example.com/logo-dark.png");
            message.GetProperty("faviconUrl").GetString().Should().Be("https://cdn.example.com/favicon.ico");
            message.GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        });

        AssertOutboxMessage(rows, "TenantSuspendedIntegrationEvent", message =>
        {
            message.GetProperty("eventId").GetGuid().Should().NotBeEmpty();
            message.GetProperty("tenantId").GetGuid().Should().Be(tenantId);
            message.GetProperty("subdomain").GetString().Should().Be(subdomain);
            message.GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        });

        AssertOutboxMessage(rows, "TenantActivatedIntegrationEvent", message =>
        {
            message.GetProperty("eventId").GetGuid().Should().NotBeEmpty();
            message.GetProperty("tenantId").GetGuid().Should().Be(tenantId);
            message.GetProperty("subdomain").GetString().Should().Be(subdomain);
            message.GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        });

        AssertOutboxMessage(rows, "TenantDeactivatedIntegrationEvent", message =>
        {
            message.GetProperty("eventId").GetGuid().Should().NotBeEmpty();
            message.GetProperty("tenantId").GetGuid().Should().Be(tenantId);
            message.GetProperty("subdomain").GetString().Should().Be(subdomain);
            message.GetProperty("occurredAt").GetDateTime().Should().NotBe(default);
        });
    }

    [Fact]
    public async Task OutboxMessages_AreNotPersisted_WhenTransactionRollsBack()
    {
        var subdomain = $"rollback-{Guid.NewGuid():N}"[..20];
        Guid tenantId;

        using (var scope = sharedFactory.Services.GetRequiredService<ITenantsModule>().CreateScope())
        {
            var db = scope.Resolve<AppDbContext>();
            var uow = scope.Resolve<IUnitOfWork>();

            await using var tx = await db.Database.BeginTransactionAsync();

            var tenant = Tenant.Create("Rollback Academy", subdomain);
            tenantId = tenant.Id;
            db.Tenants.Add(tenant);

            await uow.SaveChangesAsync(CancellationToken.None);

            // While still inside the uncommitted transaction, OutboxMessage must be present (not bypassed).
            var uncommitted = await db.Database
                .SqlQuery<OutboxRow>($"""SELECT "MessageType", "Body" FROM "Tenants"."OutboxMessage" WHERE "Body" ILIKE {$"%{tenantId}%"}""")
                .ToListAsync();
            uncommitted.Should().ContainSingle(r => r.MessageType.Contains("TenantCreatedIntegrationEvent", StringComparison.Ordinal));

            await tx.RollbackAsync();
        }

        var rows = await GetOutboxMessagesForTenantAsync(sharedFactory.Services, tenantId);
        rows.Should().BeEmpty();

        using var verifyScope = sharedFactory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var exists = await verifyDb.Tenants
            .IgnoreQueryFilters()
            .AnyAsync(t => t.Id == tenantId);
        exists.Should().BeFalse();
    }

    private static async Task<List<OutboxRow>> GetOutboxMessagesForTenantAsync(IServiceProvider services, Guid tenantId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var idFilter = $"%{tenantId}%";

        return await db.Database
            .SqlQuery<OutboxRow>(
                $"""
                SELECT "MessageType", "Body"
                FROM "Tenants"."OutboxMessage"
                WHERE "Body" ILIKE {idFilter}
                """)
            .ToListAsync();
    }

    private static void AssertOutboxMessage(
        List<OutboxRow> rows,
        string eventTypeName,
        Action<JsonElement> assertMessage)
    {
        var actualTypes = string.Join(", ", rows.Select(r => r.MessageType));
        var row = rows.Should().ContainSingle(
            r => r.MessageType.Contains(eventTypeName, StringComparison.Ordinal),
            $"actual MessageTypes were: [{actualTypes}]").Subject;
        using var doc = JsonDocument.Parse(row.Body);
        assertMessage(doc.RootElement.GetProperty("message"));
    }
}
