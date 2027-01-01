using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;
using AlphaZero.Shared.Queries;
using FluentAssertions;
using Xunit;

namespace Library.Tests.Integration.Security;

[Collection("LibrarySecurityIntegration")]
public class LibrarySearchAndAuditTests
{
    private readonly HttpClient _client;

    public LibrarySearchAndAuditTests(SecurityApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string uri,
        string persona,
        Guid tenantId,
        object? body = null,
        Guid? scopedLibraryId = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-TenantId", tenantId.ToString());
        request.Headers.Add("X-Persona", persona);
        if (scopedLibraryId.HasValue)
        {
            request.Headers.Add("X-Scoped-Library-Id", scopedLibraryId.Value.ToString());
        }
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    private async Task<(Guid LibraryId, Guid BatchId, List<string> RawCodes)> SetupBatchAsync(
        Guid tenantId,
        string name,
        int quantity = 2,
        bool distribute = true)
    {
        var courseArn = $"az:course:{tenantId}:courses/course/t15-{Guid.NewGuid():N}";

        var libRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, "/library/libraries", "Manager", tenantId,
            new { Name = name, Address = "Main St", ContactNumber = "123" }));
        libRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var libraryId = (await libRes.Content.ReadFromJsonAsync<JsonDocument>())!.RootElement.GetProperty("id").GetGuid();

        var authRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/resources", "Accountant", tenantId,
            new { Id = libraryId, ResourceArn = courseArn }));
        authRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var genRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/libraries/{libraryId}/access-codes/generate", "Manager", tenantId,
            new { LibraryId = libraryId, Quantity = quantity, TargetResourceArn = courseArn, FaceValue = 25m }));
        genRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var genBody = await genRes.Content.ReadFromJsonAsync<JsonDocument>();
        var batchId = genBody!.RootElement.GetProperty("batchId").GetGuid();
        var rawCodes = genBody.RootElement.GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToList();

        if (distribute)
        {
            var distRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, $"/library/access-codes/batches/{batchId}/distribute", "Manager", tenantId, new { }));
            distRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        return (libraryId, batchId, rawCodes);
    }

    [Fact]
    public async Task SearchAccessCodes_Worker_ExactHashMatch_ZeroPlaintext_And_CrossLibraryIsolation()
    {
        var tenantId = Guid.NewGuid();
        var (libA, _, codesA) = await SetupBatchAsync(tenantId, "Search Lib A", quantity: 1);
        var (libB, _, codesB) = await SetupBatchAsync(tenantId, "Search Lib B", quantity: 1);
        var rawA = codesA[0];
        var rawB = codesB[0];

        // 1. Exact hash match for own library succeeds with ZERO plaintext/hash fields
        var okRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/search?libraryId={libA}&rawCode={Uri.EscapeDataString(rawA)}",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        okRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await okRes.Content.ReadAsStringAsync();
        json.Should().NotContain(rawA);
        json.ToLowerInvariant().Should().NotContain("codehash");
        var paged = JsonSerializer.Deserialize<PagedResult<AccessCodeSummaryDto>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        paged!.TotalCount.Should().Be(1);
        paged.Items.Single().LibraryId.Should().Be(libA);
        paged.Items.Single().Status.Should().Be("Distributed");

        // 2. Partial/substring rawCode returns zero rows (never LIKE/substring)
        var partial = rawA[..Math.Max(1, rawA.Length / 2)];
        var partialRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/search?libraryId={libA}&rawCode={Uri.EscapeDataString(partial)}",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        partialRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var partialPaged = await partialRes.Content.ReadFromJsonAsync<PagedResult<AccessCodeSummaryDto>>();
        partialPaged!.TotalCount.Should().Be(0);

        // 3. Worker passing libraryId=B gets 403 Forbidden
        var otherLibRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/search?libraryId={libB}",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        otherLibRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Worker omitting libraryId gets 403 Forbidden
        var noLibRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            "/library/access-codes/search",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        noLibRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 5. Worker scoped to A searching with rawCode belonging to B returns 0 rows (never leaks B's code)
        var crossCodeRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/search?libraryId={libA}&rawCode={Uri.EscapeDataString(rawB)}",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        crossCodeRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var crossCodePaged = await crossCodeRes.Content.ReadFromJsonAsync<PagedResult<AccessCodeSummaryDto>>();
        crossCodePaged!.TotalCount.Should().Be(0);

        // 6. Accountant lacks library:SellCodes -> 403
        var accountantRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/search?libraryId={libA}",
            "Accountant",
            tenantId));
        accountantRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AuditLogs_Accountant_TenantWide_And_ActionFilter()
    {
        var tenantId = Guid.NewGuid();
        var (libA, _, codesA) = await SetupBatchAsync(tenantId, "Audit Lib A", quantity: 1);
        await SetupBatchAsync(tenantId, "Audit Lib B", quantity: 1, distribute: false);

        // Sell one code in Library A
        var sellRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, "/library/access-codes/sell", "Worker", tenantId,
            new { RawCode = codesA[0], LibraryId = libA }, scopedLibraryId: libA));
        sellRes.StatusCode.Should().Be(HttpStatusCode.Created);

        // Accountant queries across all libraries with no libraryId
        var allRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, "/library/audit-logs", "Accountant", tenantId));
        allRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var allPaged = await allRes.Content.ReadFromJsonAsync<PagedResult<LibraryAuditLogDto>>();
        allPaged!.TotalCount.Should().BeGreaterThanOrEqualTo(4); // 2 Minted + 1 Distributed + 1 Sold

        // Filter action=Sold
        var soldRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, "/library/audit-logs?action=Sold", "Accountant", tenantId));
        soldRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var soldPaged = await soldRes.Content.ReadFromJsonAsync<PagedResult<LibraryAuditLogDto>>();
        soldPaged!.TotalCount.Should().Be(1);
        soldPaged.Items.Single().Action.Should().Be("Sold");

        // Filter action=Generated maps to stored "Minted"
        var genRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, "/library/audit-logs?action=Generated", "Accountant", tenantId));
        genRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var genPaged = await genRes.Content.ReadFromJsonAsync<PagedResult<LibraryAuditLogDto>>();
        genPaged!.TotalCount.Should().Be(2);

        // Invalid action returns 400
        var badRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, "/library/audit-logs?action=Bogus", "Accountant", tenantId));
        badRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Worker gets 403
        var workerRes = await _client.SendAsync(CreateRequest(HttpMethod.Get, "/library/audit-logs", "Worker", tenantId));
        workerRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InventoryReads_ManagerSucceeds_WorkerGets403_And_MissingBatchReturns404()
    {
        var tenantId = Guid.NewGuid();
        var (libA, batchA, codesA) = await SetupBatchAsync(tenantId, "Inv Lib A", quantity: 2, distribute: true);
        var (_, batchB, _) = await SetupBatchAsync(tenantId, "Inv Lib B", quantity: 1, distribute: false);

        // Sell one code so batch has 1 Distributed and 1 Sold
        var sellRes = await _client.SendAsync(CreateRequest(HttpMethod.Post, "/library/access-codes/sell", "Worker", tenantId,
            new { RawCode = codesA[0], LibraryId = libA }, scopedLibraryId: libA));
        sellRes.StatusCode.Should().Be(HttpStatusCode.Created);

        // Manager reads per-library access codes
        var codesRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/libraries/{libA}/access-codes",
            "Manager",
            tenantId,
            scopedLibraryId: libA));
        codesRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var codesJson = await codesRes.Content.ReadAsStringAsync();
        codesJson.Should().NotContain(codesA[0]);
        codesJson.Should().NotContain(codesA[1]);
        var codesPaged = JsonSerializer.Deserialize<PagedResult<AccessCodeSummaryDto>>(codesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        codesPaged!.TotalCount.Should().Be(2);

        // Manager reads batch status counts
        var batchRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/batches/{batchA}",
            "Manager",
            tenantId,
            scopedLibraryId: libA));
        batchRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var batchDto = await batchRes.Content.ReadFromJsonAsync<BatchStatusDto>();
        batchDto!.TotalCodes.Should().Be(2);
        batchDto.Distributed.Should().Be(1);
        batchDto.Sold.Should().Be(1);
        batchDto.Minted.Should().Be(0);

        // Manager scoped to A reading B's batch gets 403 Forbidden
        var crossBatchRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/batches/{batchB}",
            "Manager",
            tenantId,
            scopedLibraryId: libA));
        crossBatchRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Missing batch returns 404
        var missingRes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/batches/{Guid.NewGuid()}",
            "Manager",
            tenantId));
        missingRes.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Worker gets 403 on both inventory reads
        var workerCodes = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/libraries/{libA}/access-codes",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        workerCodes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var workerBatch = await _client.SendAsync(CreateRequest(
            HttpMethod.Get,
            $"/library/access-codes/batches/{batchA}",
            "Worker",
            tenantId,
            scopedLibraryId: libA));
        workerBatch.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
