using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.GenerateAdminCode;
using AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.VoidCode;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentAssertions;
using Library.Tests.Integration.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Library.Tests.Integration.Security;

[Collection("LibrarySecurityIntegration")]
public class PermissionWiringTests
{
    private readonly SecurityApiFactory _factory;
    private readonly HttpClient _client;

    public PermissionWiringTests(SecurityApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string uri, string persona, Guid tenantId, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-TenantId", tenantId.ToString());
        request.Headers.Add("X-Persona", persona);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    [Fact]
    public async Task VoidCode_Worker_Should_Return403Forbidden()
    {
        // Arrange: Mint an admin code first as Admin
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/void-worker-test";

        var mintReq = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Admin", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });
        var mintRes = await _client.SendAsync(mintReq);
        mintRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var rawCode = (await mintRes.Content.ReadFromJsonAsync<GenerateAdminCodeResponse>())!.PlainTextCode;

        // Act: Worker attempts to void the valid code
        var voidReq = CreateRequest(HttpMethod.Post, "/library/access-codes/void", "Worker", tenantId,
            new VoidCodeRequest { RawCode = rawCode, Reason = "Worker void attempt" });
        var voidRes = await _client.SendAsync(voidReq);

        // Assert: Worker has no sell/void permissions
        voidRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task VoidCode_Accountant_Should_Return403Forbidden()
    {
        // Arrange: Mint an admin code first as Admin
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/void-accountant-test";

        var mintReq = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Admin", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });
        var mintRes = await _client.SendAsync(mintReq);
        mintRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var rawCode = (await mintRes.Content.ReadFromJsonAsync<GenerateAdminCodeResponse>())!.PlainTextCode;

        // Act: Accountant has library:Audit only, attempts to void the code
        var voidReq = CreateRequest(HttpMethod.Post, "/library/access-codes/void", "Accountant", tenantId,
            new VoidCodeRequest { RawCode = rawCode, Reason = "Accountant audit check" });
        var voidRes = await _client.SendAsync(voidReq);

        // Assert: Accountant cannot void codes (requires library:SellCodes)
        voidRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task VoidCode_Manager_Should_SucceedWith204()
    {
        // Arrange: Mint an admin code first as Admin
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/void-sec-test";

        var mintReq = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Admin", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });
        var mintRes = await _client.SendAsync(mintReq);
        mintRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var rawCode = (await mintRes.Content.ReadFromJsonAsync<GenerateAdminCodeResponse>())!.PlainTextCode;

        // Act: Manager (has library:SellCodes) voids the code
        var voidReq = CreateRequest(HttpMethod.Post, "/library/access-codes/void", "Manager", tenantId,
            new VoidCodeRequest { RawCode = rawCode, Reason = "Damaged during handling" });
        var voidRes = await _client.SendAsync(voidReq);

        // Assert: Manager can void codes
        voidRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private async Task<(Guid LibraryId, Guid BatchId, List<string> RawCodes)> SetupDistributedBatchAsync(Guid tenantId, string name = "POS Library")
    {
        var courseArn = $"az:course:{tenantId}:courses/course/sec-{Guid.NewGuid():N}";

        var libRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, "/library/libraries", "Manager", tenantId,
            new { Name = name, Address = "Main St", ContactNumber = "123" }));
        libRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var libBody = await libRes.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>();
        var libraryId = libBody!.RootElement.GetProperty("id").GetGuid();

        var authRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/resources", "Accountant", tenantId,
            new { Id = libraryId, ResourceArn = courseArn }));
        authRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var genRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/access-codes/generate", "Manager", tenantId,
            new { LibraryId = libraryId, Quantity = 2, TargetResourceArn = courseArn, FaceValue = 25m }));
        genRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var genBody = await genRes.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>();
        var batchId = genBody!.RootElement.GetProperty("batchId").GetGuid();
        var rawCodes = genBody.RootElement.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToList();

        var distRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/distribute", "Manager", tenantId, new { }));
        distRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return (libraryId, batchId, rawCodes);
    }

    [Fact]
    public async Task SellCode_Worker_ForOwnLibrary_Should_SucceedWith201()
    {
        var tenantId = Guid.NewGuid();
        var (libraryA, _, rawCodes) = await SetupDistributedBatchAsync(tenantId, "Library A");

        var sellReq = CreateRequest(HttpMethod.Post, "/library/access-codes/sell", "Worker", tenantId,
            new { RawCode = rawCodes[0], LibraryId = libraryA });
        sellReq.Headers.Add("X-Scoped-Library-Id", libraryA.ToString());

        var response = await _client.SendAsync(sellReq);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task SellCode_Worker_ScopedToLibraryA_SellingCodeOwnedByLibraryB_Should_Return403Forbidden()
    {
        var tenantId = Guid.NewGuid();
        var (libraryA, _, _) = await SetupDistributedBatchAsync(tenantId, "Library A");
        var (_, _, rawCodesB) = await SetupDistributedBatchAsync(tenantId, "Library B");

        // Worker scoped to Library A attempts to sell Library B's code while passing LibraryId = A
        var sellReq = CreateRequest(HttpMethod.Post, "/library/access-codes/sell", "Worker", tenantId,
            new { RawCode = rawCodesB[0], LibraryId = libraryA });
        sellReq.Headers.Add("X-Scoped-Library-Id", libraryA.ToString());

        var response = await _client.SendAsync(sellReq);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task DistributeBatch_WorkerAndAccountant_Should_Return403Forbidden_WhileManagerSucceeds()
    {
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/dist-rbac-{Guid.NewGuid():N}";

        var libRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, "/library/libraries", "Manager", tenantId,
            new { Name = "Dist Lib", Address = "Main St", ContactNumber = "123" }));
        var libraryId = (await libRes.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>())!.RootElement.GetProperty("id").GetGuid();

        await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/resources", "Accountant", tenantId,
            new { Id = libraryId, ResourceArn = courseArn }));

        var genRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/access-codes/generate", "Manager", tenantId,
            new { LibraryId = libraryId, Quantity = 1, TargetResourceArn = courseArn, FaceValue = 25m }));
        var batchId = (await genRes.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>())!.RootElement.GetProperty("batchId").GetGuid();

        var workerRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/distribute", "Worker", tenantId, new { }));
        var accountantRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/distribute", "Accountant", tenantId, new { }));
        var managerRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/distribute", "Manager", tenantId, new { }));

        workerRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        accountantRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        managerRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GenerateBatch_Worker_Should_Return403Forbidden()
    {
        var tenantId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();
        var request = CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/access-codes/generate", "Worker", tenantId,
            new { LibraryId = libraryId, Quantity = 1, TargetResourceArn = $"az:course:{tenantId}:courses/course/gen-w", FaceValue = 10m });

        var response = await _client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task VoidBatch_Accountant_Should_Return403Forbidden_WhileManagerSucceeds()
    {
        var tenantId = Guid.NewGuid();
        var (_, batchId, _) = await SetupDistributedBatchAsync(tenantId, "Void Batch Lib");

        var accountantRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/void", "Accountant", tenantId,
            new { BatchId = batchId, Reason = "Accountant attempt" }));
        var managerRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/void", "Manager", tenantId,
            new { BatchId = batchId, Reason = "Manager recall" }));

        accountantRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        managerRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-1, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListLibraries_InvalidPagination_Should_Return400BadRequest(int page, int perPage)
    {
        var tenantId = Guid.NewGuid();
        var request = CreateRequest(HttpMethod.Get, $"/library/libraries?page={page}&perPage={perPage}", "Accountant", tenantId);

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SellCode_Accountant_Should_Return403Forbidden()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var sellReq = CreateRequest(HttpMethod.Post, "/library/access-codes/sell", "Accountant", tenantId,
            new { RawCode = "ANY-CODE" });

        // Act
        var response = await _client.SendAsync(sellReq);

        // Assert: Accountant lacks library:SellCodes
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GenerateAdminCode_Worker_Should_Return403Forbidden()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/mint-worker-test";
        var request = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Worker", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });

        // Act
        var response = await _client.SendAsync(request);

        // Assert: Worker has no mint permissions
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GenerateAdminCode_Accountant_Should_Return403Forbidden()
    {
        // Arrange: Accountant has library:Audit only, must NOT be able to mint admin codes (requires library:GenerateCodes)
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/mint-accountant-test";
        var request = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Accountant", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });

        // Act
        var response = await _client.SendAsync(request);

        // Assert: Accountant cannot mint admin codes
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GenerateAdminCode_Admin_Should_SucceedWith201()
    {
        // Arrange: Admin has library:GenerateCodes
        var tenantId = Guid.NewGuid();
        var courseArn = $"az:course:{tenantId}:courses/course/mint-admin-test";
        var request = CreateRequest(HttpMethod.Post, "/library/admin/access-codes/generate-single", "Admin", tenantId,
            new GenerateAdminCodeRequest { TargetResourceArn = courseArn });

        // Act
        var response = await _client.SendAsync(request);

        // Assert: Admin can generate admin codes
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<GenerateAdminCodeResponse>();
        body.Should().NotBeNull();
        body!.PlainTextCode.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task ListLibraries_Accountant_Should_SucceedWith200_While_Worker_Returns403()
    {
        // Arrange
        var tenantId = Guid.NewGuid();

        // Act 1: Worker has no audit read permission
        var workerReq = CreateRequest(HttpMethod.Get, "/library/libraries", "Worker", tenantId);
        var workerRes = await _client.SendAsync(workerReq);

        // Act 2: Accountant has library:Audit permission
        var accountantReq = CreateRequest(HttpMethod.Get, "/library/libraries", "Accountant", tenantId);
        var accountantRes = await _client.SendAsync(accountantReq);

        // Assert
        workerRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        accountantRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetLibrary_Worker_Should_Return403Forbidden()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();

        // Act: Worker lacks library:Audit permission
        var request = CreateRequest(HttpMethod.Get, $"/library/libraries/{libraryId}", "Worker", tenantId);
        var response = await _client.SendAsync(request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetLibrary_Manager_ScopedToAnotherLibrary_Should_Return403Forbidden()
    {
        // Arrange: Manager scoped to Library A
        var tenantId = Guid.NewGuid();
        var libraryA = Guid.NewGuid();
        var libraryB = Guid.NewGuid();

        // Act: Manager attempts to read Library B
        var request = CreateRequest(HttpMethod.Get, $"/library/libraries/{libraryB}", "Manager", tenantId);
        request.Headers.Add("X-Scoped-Library-Id", libraryA.ToString());
        var response = await _client.SendAsync(request);

        // Assert: AccessControl rejects cross-library access with 403 Forbidden
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task VoidBatch_Worker_Should_Return403Forbidden()
    {
        // Arrange: Worker lacks library:SellCodes
        var tenantId = Guid.NewGuid();
        var batchId = Guid.NewGuid();

        // Act: Worker attempts batch recall
        var request = CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/void", "Worker", tenantId,
            new { BatchId = batchId, Reason = "Worker attempt" });
        var response = await _client.SendAsync(request);

        // Assert: 403 Forbidden
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task VoidBatch_UnassignedBatch_WorkerScopedToL1_Forbidden_And_AcademyManager_Succeeds()
    {
        var tenantId = Guid.NewGuid();
        var libraryL1 = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var courseArn = AlphaZero.Shared.Domain.ResourceArn.Create($"az:course:{tenantId}:courses/course/unassigned-void-{Guid.NewGuid():N}").Value;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Library.Infrastructure.Persistance.AppDbContext>();
            db.AccessCodes.Add(new AlphaZero.Modules.Library.Infrastructure.Models.AccessCodeDataModel
            {
                Id = Guid.NewGuid(),
                CodeHash = $"hash-{Guid.NewGuid():N}",
                TenantId = tenantId,
                LibraryId = null,
                StrategyId = "CourseEnrollment",
                TargetResourceArn = courseArn,
                Metadata = System.Text.Json.JsonDocument.Parse("{}"),
                Status = AlphaZero.Modules.Library.Domain.AccessCodeStatus.Distributed,
                BatchId = batchId,
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Worker scoped to L1 cannot void unassigned batch (zero mutation)
        var workerReq = CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/void", "Worker", tenantId,
            new { BatchId = batchId, Reason = "Worker void unassigned" });
        workerReq.Headers.Add("X-Scoped-Library-Id", libraryL1.ToString());
        var workerRes = await _client.SendAsync(workerReq);
        workerRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var statusAfterWorker = await _client.SendAsync(CreateRequest(HttpMethod.Get, $"/library/access-codes/batches/{batchId}", "Manager", tenantId));
        statusAfterWorker.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterWorkerJson = await statusAfterWorker.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>();
        afterWorkerJson!.RootElement.GetProperty("voided").GetInt32().Should().Be(0);

        // Academy-scoped Manager can void unassigned batch
        var managerRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/void", "Manager", tenantId,
            new { BatchId = batchId, Reason = "Manager recall unassigned" }));
        managerRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var statusAfterManager = await _client.SendAsync(CreateRequest(HttpMethod.Get, $"/library/access-codes/batches/{batchId}", "Manager", tenantId));
        statusAfterManager.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterManagerJson = await statusAfterManager.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>();
        afterManagerJson!.RootElement.GetProperty("voided").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task VoidBatch_WorkerScopedToL1_CannotVoidBatchBoundToL2()
    {
        var tenantId = Guid.NewGuid();
        var (libraryL2, batchL2, _) = await SetupDistributedBatchAsync(tenantId, "Library L2");
        var libraryL1 = Guid.NewGuid();
        libraryL1.Should().NotBe(libraryL2);

        var workerReq = CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchL2}/void", "Worker", tenantId,
            new { BatchId = batchL2, Reason = "Worker cross-library void" });
        workerReq.Headers.Add("X-Scoped-Library-Id", libraryL1.ToString());
        var workerRes = await _client.SendAsync(workerReq);

        workerRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var statusRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, $"/library/access-codes/batches/{batchL2}", "Manager", tenantId));
        statusRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var statusJson = await statusRes.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>();
        statusJson!.RootElement.GetProperty("voided").GetInt32().Should().Be(0);
    }
}
