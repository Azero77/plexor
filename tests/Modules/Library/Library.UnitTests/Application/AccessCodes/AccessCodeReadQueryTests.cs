using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetBatchStatus;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetLibraryAccessCodes;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.SearchAccessCodes;
using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Modules.Library.Domain;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace Library.UnitTests.Application.AccessCodes;

public class AccessCodeReadQueryTests
{
    private readonly ILibraryQueryService _queryService = Substitute.For<ILibraryQueryService>();
    private readonly IPasswordHasher _passwordHasher = Substitute.For<IPasswordHasher>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly ResourceAuthorizationService _resourceAuth;

    public AccessCodeReadQueryTests()
    {
        _authContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(new AuthorizationContext { AuthenticationMethod = "TenantUser" });
        _resourceAuth = new ResourceAuthorizationService(_authContextProvider, _policyEvaluator);
    }

    [Fact]
    public void AccessCodeSummaryDto_Should_HaveZeroPlaintextOrHashFields()
    {
        var propNames = typeof(AccessCodeSummaryDto)
            .GetProperties()
            .Select(p => p.Name.ToLowerInvariant())
            .ToList();

        propNames.Should().NotContain(n => n.Contains("raw"));
        propNames.Should().NotContain(n => n.Contains("plain"));
        propNames.Should().NotContain(n => n.Contains("hash"));
        propNames.Should().NotContain(n => n.Contains("secret"));
        propNames.Should().NotContain(n => n == "code");
    }

    [Fact]
    public async Task SearchAccessCodes_Should_HashRawCode_BeforeQuerying()
    {
        var libraryId = Guid.NewGuid();
        var rawCode = "AB12-CD34";
        var hashed = "HASHED-VALUE";
        _passwordHasher.HashPassword(rawCode).Returns(hashed);

        var expected = new PagedResult<AccessCodeSummaryDto>([], 0, 1, 25);
        _queryService.SearchAccessCodesAsync(
            libraryId,
            hashed,
            null,
            AccessCodeStatus.Distributed,
            1,
            25,
            Arg.Any<CancellationToken>())
            .Returns(expected);

        var handler = new SearchAccessCodesQueryHandler(_queryService, _passwordHasher);
        var result = await handler.Handle(
            new SearchAccessCodesQuery(libraryId, rawCode, null, "Distributed", 1, 25),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        _passwordHasher.Received(1).HashPassword(rawCode);
        await _queryService.Received(1).SearchAccessCodesAsync(
            libraryId,
            hashed,
            null,
            AccessCodeStatus.Distributed,
            1,
            25,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, 25, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, 101, false)]
    [InlineData(1, 25, true)]
    public async Task SearchAccessCodesValidator_Should_ValidatePagination(int page, int perPage, bool isValid)
    {
        var validator = new SearchAccessCodesQueryValidator();
        var result = await validator.ValidateAsync(new SearchAccessCodesQuery(null, null, null, null, page, perPage));
        result.IsValid.Should().Be(isValid);
    }

    [Fact]
    public async Task SearchAccessCodesValidator_Should_RejectInvalidStatus()
    {
        var validator = new SearchAccessCodesQueryValidator();
        var result = await validator.ValidateAsync(new SearchAccessCodesQuery(null, null, null, "Bogus"));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task GetLibraryAccessCodesValidator_Should_RequireNonEmptyLibraryId()
    {
        var validator = new GetLibraryAccessCodesQueryValidator();
        var result = await validator.ValidateAsync(new GetLibraryAccessCodesQuery(Guid.Empty, null, null));
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task GetBatchStatus_Should_Return404_WhenBatchMissing()
    {
        var tenantId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns((BatchStatusDto?)null);

        var handler = new GetBatchStatusQueryHandler(_queryService, _tenantProvider, _resourceAuth);
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Batch.NotFound");
    }

    [Fact]
    public async Task GetBatchStatus_Should_ReEvaluateAuditPermission_OnOwningLibrary()
    {
        var tenantId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);

        var dto = new BatchStatusDto(batchId, libraryId, $"az:course:{tenantId}:courses/course/1", 2, 1, 1, 0, 0, 0, 0, DateTime.UtcNow);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns(dto);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Forbidden"));

        var handler = new GetBatchStatusQueryHandler(_queryService, _tenantProvider, _resourceAuth);
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == Permissions.Library.Audit.Name
            && c.ResourceType == "library"
            && c.ResourcePath == $"libraries/library/{libraryId}"));
    }

    [Fact]
    public async Task GetBatchStatus_Should_Succeed_WhenLibraryScopedCallerOwnsBatch()
    {
        var tenantId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);

        var dto = new BatchStatusDto(batchId, libraryId, $"az:course:{tenantId}:courses/course/1", 2, 1, 1, 0, 0, 0, 0, DateTime.UtcNow);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns(dto);
        _policyEvaluator.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == Permissions.Library.Audit.Name
                && c.ResourceType == "library"
                && c.ResourcePath == $"libraries/library/{libraryId}"))
            .Returns(Result.Success);

        var handler = new GetBatchStatusQueryHandler(_queryService, _tenantProvider, _resourceAuth);
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().BeEquivalentTo(dto);
        await _policyEvaluator.DidNotReceive().Authorize(Arg.Is<AuthorizationContext>(c =>
            c.ResourceType == "tenant"));
    }

    [Fact]
    public async Task GetBatchStatus_Should_Return403_WhenLibraryScopedCallerRequestsUnassignedBatch()
    {
        var tenantId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var expectedTenantArn = ResourceArn.ForTenant(tenantId);
        _tenantProvider.GetTenant().Returns(tenantId);

        var dto = new BatchStatusDto(batchId, null, $"az:course:{tenantId}:courses/course/1", 5, 5, 0, 0, 0, 0, 0, DateTime.UtcNow);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns(dto);
        _policyEvaluator.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == Permissions.Library.Audit.Name
                && c.ResourceType == expectedTenantArn.Service
                && c.ResourcePath == expectedTenantArn.ResourcePath))
            .Returns(Error.Forbidden("Access.Denied", "Forbidden"));

        var handler = new GetBatchStatusQueryHandler(_queryService, _tenantProvider, _resourceAuth);
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task GetBatchStatus_Should_Succeed_WhenTenantScopedCallerRequestsUnassignedBatch()
    {
        var tenantId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var expectedTenantArn = ResourceArn.ForTenant(tenantId);
        _tenantProvider.GetTenant().Returns(tenantId);

        var dto = new BatchStatusDto(batchId, null, $"az:course:{tenantId}:courses/course/1", 5, 5, 0, 0, 0, 0, 0, DateTime.UtcNow);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns(dto);
        _policyEvaluator.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == Permissions.Library.Audit.Name
                && c.ResourceType == expectedTenantArn.Service
                && c.ResourcePath == expectedTenantArn.ResourcePath))
            .Returns(Result.Success);

        var handler = new GetBatchStatusQueryHandler(_queryService, _tenantProvider, _resourceAuth);
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().BeEquivalentTo(dto);
    }

    [Fact]
    public async Task GetBatchStatus_WhenAuthorizationContextMissing_Should_FailClosedWithUnauthorized()
    {
        var tenantId = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);

        var dto = new BatchStatusDto(batchId, null, $"az:course:{tenantId}:courses/course/1", 5, 5, 0, 0, 0, 0, 0, DateTime.UtcNow);
        _queryService.GetBatchStatusAsync(batchId, Arg.Any<CancellationToken>()).Returns(dto);

        var missingContextProvider = Substitute.For<IAuthorizationContextProvider>();
        missingContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var handler = new GetBatchStatusQueryHandler(
            _queryService,
            _tenantProvider,
            new ResourceAuthorizationService(missingContextProvider, _policyEvaluator));
        var result = await handler.Handle(new GetBatchStatusQuery(batchId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Auth.Unauthenticated");
        await _policyEvaluator.DidNotReceive().Authorize(Arg.Any<AuthorizationContext>());
    }

    [Fact]
    public void GetBatchStatusQueryHandler_Should_RequireResourceAuthorizationService()
    {
        var ctor = typeof(GetBatchStatusQueryHandler).GetConstructors().Single();
        var param = ctor.GetParameters().Single(p => p.ParameterType == typeof(ResourceAuthorizationService));

        param.IsOptional.Should().BeFalse();
        param.HasDefaultValue.Should().BeFalse();
        new System.Reflection.NullabilityInfoContext().Create(param).ReadState
            .Should().Be(System.Reflection.NullabilityState.NotNull);
    }
}
