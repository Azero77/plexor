using AlphaZero.Modules.Library.Presentation;
using AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.GetBatchStatus;
using AlphaZero.Shared.Authorization;
using FastEndpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Library.UnitTests.Presentation;

public class GetBatchStatusEndpointAuthTests
{
    [Fact]
    public void Configure_Should_NotRegisterTenantOrGlobalAccessControlRequirement()
    {
        var endpoint = Factory.Create<GetBatchStatusEndpoint>(new LibraryModule());
        endpoint.Configure();

        var metadata = endpoint.Definition.EndpointMetadata ?? [];
        metadata.Should().NotContainItemsAssignableTo<AccessControlWithTenantRequirement>(
            "a tenant-level IAMPreprocessor gate rejects library-scoped library:Audit callers with 403 before GetBatchStatusQueryHandler can evaluate against the owning library");
        metadata.Should().NotContainItemsAssignableTo<GlobalAccessControlRequirement>(
            "authorization is evaluated per-batch against the owning library (or tenant for unassigned batches) in GetBatchStatusQueryHandler");
    }

    [Fact]
    public async Task HandleAsync_Should_Return401_WhenUnauthenticated()
    {
        var endpoint = Factory.Create<GetBatchStatusEndpoint>(new LibraryModule());
        endpoint.HttpContext.Response.Body = new MemoryStream();

        await endpoint.HandleAsync(new GetBatchStatusRequest(Guid.NewGuid()), CancellationToken.None);

        endpoint.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }
}
