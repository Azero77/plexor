using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Modules.Tenants.Presentation;
using AlphaZero.Modules.Tenants.Tests.Integration.Abstractions;
using AlphaZero.Shared.Application;
using Autofac;
using ErrorOr;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Tenants.Tests.Integration;

[Collection("TenantsApi")]
public class CreateTenantConcurrencyTests(TenantsApiFactory factory)
{
    [Fact]
    public async Task CreateTenant_ConcurrentDuplicateSubdomain_ReturnsOneCreatedAndOneConflict()
    {
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var subdomain = $"race-{Guid.NewGuid():N}"[..20];

        var payload = new
        {
            name = "Race Academy",
            subdomain,
            primaryColor = "#1E3A8A"
        };

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var requestA = Task.Run(async () =>
        {
            await startGate.Task;
            return await clientA.PostAsJsonAsync("/tenants", payload);
        });

        var requestB = Task.Run(async () =>
        {
            await startGate.Task;
            return await clientB.PostAsJsonAsync("/tenants", payload);
        });

        startGate.SetResult();
        var responses = await Task.WhenAll(requestA, requestB);

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo(
            [HttpStatusCode.Created, HttpStatusCode.Conflict]);

        var conflictResponse = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        using var doc = JsonDocument.Parse(await conflictResponse.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("title").GetString().Should().Be("Tenant.SubdomainNotUnique");
        doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()
            .Should().Be("Tenant.SubdomainNotUnique");
    }

    [Fact]
    public async Task UnitOfWork_DuplicateSubdomainUniqueViolation_MapsToConflictError()
    {
        var subdomain = $"uow-{Guid.NewGuid():N}"[..20];
        var tenantsModule = factory.Services.GetRequiredService<TenantsModule>();

        var branding = TenantBranding.Create("#1E3A8A").Value;

        // First tenant committed cleanly.
        await using (var scope1 = tenantsModule.CreateScope())
        {
            var db1 = scope1.Resolve<AppDbContext>();
            var uow1 = scope1.Resolve<IUnitOfWork>();

            db1.Tenants.Add(Tenant.Create("First Academy", subdomain, branding));
            var firstSave = await uow1.SaveChangesOrErrorAsync(CancellationToken.None);
            firstSave.IsError.Should().BeFalse();
        }

        // Second tenant bypasses pre-insert check and hits PostgreSQL IX_Tenants_Subdomain directly.
        await using (var scope2 = tenantsModule.CreateScope())
        {
            var db2 = scope2.Resolve<AppDbContext>();
            var uow2 = scope2.Resolve<IUnitOfWork>();

            db2.Tenants.Add(Tenant.Create("Duplicate Academy", subdomain, branding));
            var duplicateSave = await uow2.SaveChangesOrErrorAsync(CancellationToken.None);

            duplicateSave.IsError.Should().BeTrue();
            duplicateSave.FirstError.Type.Should().Be(ErrorType.Conflict);
            duplicateSave.FirstError.Code.Should().Be("Tenant.SubdomainNotUnique");
        }
    }
}
