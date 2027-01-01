using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;
using NSubstitute;

namespace AlphaZero.Modules.Assessments.UnitTests.Application;

public sealed class QueryAuthorizationBehaviorTests
{
    private sealed record TestQuery(Guid Id) : IRequest<ErrorOr<TestDto>>;
    private sealed record TestDto(Guid Id, Guid TenantId, Guid OwnerId, Guid ParentId, string Secret);

    private sealed class StubAuthorizer(
        bool allowAnonymous = false,
        NotFoundPolicy notFoundPolicy = NotFoundPolicy.MaskAsForbidden,
        Func<TestQuery, AuthorizationContext, PermissionRequirement?>? preRead = null,
        Func<TestDto, Guid?>? resourceTenantId = null,
        Func<TestDto, AuthorizationContext, PermissionRequirement?>? postRead = null,
        Func<TestQuery, TestDto, AuthorizationContext?, bool>? canAccess = null)
        : IQueryAuthorizer<TestQuery, TestDto>
    {
        public bool AllowAnonymous => allowAnonymous;
        public NotFoundPolicy NotFoundPolicy => notFoundPolicy;

        public PermissionRequirement? GetPreReadRequirement(TestQuery request, AuthorizationContext context)
            => preRead?.Invoke(request, context);

        public Guid? GetResourceTenantId(TestDto response)
            => resourceTenantId?.Invoke(response);

        public PermissionRequirement? GetPostReadStaffRequirement(TestDto response, AuthorizationContext context)
            => postRead?.Invoke(response, context);

        public bool CanAccessLoadedResource(TestQuery request, TestDto response, AuthorizationContext? context)
            => canAccess?.Invoke(request, response, context) ?? false;
    }

    private static AuthorizationContext AuthenticatedContext(Guid? userId = null, Guid? tenantId = null, string authMethod = "TenantUser") =>
        new()
        {
            Id = userId ?? Guid.NewGuid(),
            TenantId = tenantId ?? Guid.NewGuid(),
            AuthenticationMethod = authMethod
        };

    private static QueryAuthorizationBehavior<TestQuery, TestDto> CreateBehavior(
        IQueryAuthorizer<TestQuery, TestDto>? authorizer,
        IAuthorizationContextProvider? contextProvider = null,
        IPolicyEvaluatorService? policyEvaluator = null)
    {
        var cp = contextProvider ?? Substitute.For<IAuthorizationContextProvider>();
        var pe = policyEvaluator ?? Substitute.For<IPolicyEvaluatorService>();
        var authorizers = authorizer is null ? [] : new[] { authorizer };
        return new QueryAuthorizationBehavior<TestQuery, TestDto>(authorizers, cp, pe);
    }

    [Fact]
    public async Task NoAuthorizerRegistered_PassesThrough()
    {
        var expected = new TestDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "ok");
        var behavior = CreateBehavior(authorizer: null);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(expected.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(expected);
        }, CancellationToken.None);

        calls.Should().Be(1);
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(expected);
    }

    [Fact]
    public async Task Unauthenticated_WhenAnonymousDisallowed_ReturnsUnauthorizedWithoutCallingHandler()
    {
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var behavior = CreateBehavior(new StubAuthorizer(allowAnonymous: false), cp);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(Guid.NewGuid()), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(new TestDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "secret"));
        }, CancellationToken.None);

        calls.Should().Be(0);
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task Unauthenticated_WhenAnonymousAllowed_RunsHandlerOnce_AndPassesNullContext()
    {
        var expected = new TestDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "public");
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var receivedContext = AuthenticatedContext();
        var behavior = CreateBehavior(
            new StubAuthorizer(
                allowAnonymous: true,
                canAccess: (_, _, ctx) => { receivedContext = ctx; return true; }),
            cp);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(expected.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(expected);
        }, CancellationToken.None);

        calls.Should().Be(1);
        receivedContext.Should().BeNull();
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(expected);
    }

    [Fact]
    public async Task FastAccept_WhenPreReadStaffAllowed_RunsHandlerOnceAndSkipsPostRead()
    {
        var tenantId = Guid.NewGuid();
        var ctx = AuthenticatedContext(tenantId: tenantId, authMethod: "Principal");
        var dto = new TestDto(Guid.NewGuid(), tenantId, Guid.NewGuid(), Guid.NewGuid(), "staff-ok");
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(ctx);
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);
        var postReadCalled = false;
        var ownerCalled = false;

        var authorizer = new StubAuthorizer(
            preRead: (_, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForServiceRoot("assessment", c.TenantId)),
            postRead: (_, _) => { postReadCalled = true; return null; },
            canAccess: (_, _, _) => { ownerCalled = true; return false; });

        var behavior = CreateBehavior(authorizer, cp, pe);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(dto.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(dto);
        }, CancellationToken.None);

        calls.Should().Be(1);
        postReadCalled.Should().BeFalse();
        ownerCalled.Should().BeFalse();
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(dto);
    }

    [Fact]
    public async Task OwnerFallback_RunsInnerHandlerExactlyOnce_AndReturnsDto()
    {
        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var dto = new TestDto(Guid.NewGuid(), tenantId, ownerId, Guid.NewGuid(), "mine");
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(userId: ownerId, tenantId: tenantId));
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "nope"));

        var authorizer = new StubAuthorizer(
            preRead: (_, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForServiceRoot("assessment", c.TenantId)),
            resourceTenantId: d => d.TenantId,
            postRead: (d, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForAssessment(c.TenantId!.Value, d.ParentId)),
            canAccess: (_, d, c) => c is not null && d.OwnerId == c.Id);

        var behavior = CreateBehavior(authorizer, cp, pe);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(dto.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(dto);
        }, CancellationToken.None);

        calls.Should().Be(1);
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(dto);
    }

    [Fact]
    public async Task FallbackDenied_RunsHandlerOnce_AndDiscardsPayload()
    {
        var tenantId = Guid.NewGuid();
        var dto = new TestDto(Guid.NewGuid(), tenantId, Guid.NewGuid(), Guid.NewGuid(), "top-secret");
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(userId: Guid.NewGuid(), tenantId: tenantId));
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "nope"));

        var authorizer = new StubAuthorizer(
            notFoundPolicy: NotFoundPolicy.MaskAsForbidden,
            resourceTenantId: d => d.TenantId,
            postRead: (d, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForAssessment(c.TenantId!.Value, d.ParentId)),
            canAccess: (_, d, c) => c is not null && d.OwnerId == c.Id);

        var behavior = CreateBehavior(authorizer, cp, pe);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(dto.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(dto);
        }, CancellationToken.None);

        calls.Should().Be(1);
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task PostReadStaffPermission_OnParentArn_GrantsAccessWithoutSecondRead()
    {
        var tenantId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var dto = new TestDto(Guid.NewGuid(), tenantId, Guid.NewGuid(), parentId, "staff-parent");
        var expectedParentArn = ResourceArn.ForAssessment(tenantId, parentId);
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(tenantId: tenantId, authMethod: "Principal"));
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Is<AuthorizationContext>(c => c.ResourcePath == expectedParentArn.ResourcePath))
            .Returns(Result.Success);
        pe.Authorize(Arg.Is<AuthorizationContext>(c => c.ResourcePath != expectedParentArn.ResourcePath))
            .Returns(Error.Forbidden("Access.Denied", "nope"));

        var authorizer = new StubAuthorizer(
            preRead: (_, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForServiceRoot("assessment", c.TenantId)),
            resourceTenantId: d => d.TenantId,
            postRead: (d, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForAssessment(c.TenantId!.Value, d.ParentId)),
            canAccess: (_, _, _) => false);

        var behavior = CreateBehavior(authorizer, cp, pe);
        var calls = 0;

        var result = await behavior.Handle(new TestQuery(dto.Id), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<TestDto>>(dto);
        }, CancellationToken.None);

        calls.Should().Be(1);
        result.IsError.Should().BeFalse();
        result.Value.Should().Be(dto);
    }

    [Theory]
    [InlineData(NotFoundPolicy.MaskAsForbidden, ErrorType.Forbidden)]
    [InlineData(NotFoundPolicy.MaskAsNotFound, ErrorType.NotFound)]
    public async Task CrossTenantDto_AlwaysDenied_AndRespectsNotFoundPolicy(NotFoundPolicy policy, ErrorType expectedErrorType)
    {
        var callerTenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var dto = new TestDto(Guid.NewGuid(), otherTenant, ownerId, Guid.NewGuid(), "other-tenant");
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(userId: ownerId, tenantId: callerTenant));
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var authorizer = new StubAuthorizer(
            notFoundPolicy: policy,
            resourceTenantId: d => d.TenantId,
            postRead: (d, c) => new PermissionRequirement("assessments:ViewSubmissions", ResourceArn.ForAssessment(c.TenantId!.Value, d.ParentId)),
            canAccess: (_, _, _) => true);

        var behavior = CreateBehavior(authorizer, cp, pe);
        var result = await behavior.Handle(new TestQuery(dto.Id), _ => Task.FromResult<ErrorOr<TestDto>>(dto), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(expectedErrorType);
        result.Value.Should().BeNull();
    }

    [Theory]
    [InlineData(NotFoundPolicy.MaskAsForbidden, ErrorType.Forbidden, "Access.Denied")]
    [InlineData(NotFoundPolicy.MaskAsNotFound, ErrorType.NotFound, "Access.NotFound")]
    public async Task NotFoundFromHandler_AppliesDeclaredNotFoundPolicy(NotFoundPolicy policy, ErrorType expectedType, string expectedCode)
    {
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext());
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "nope"));

        var behavior = CreateBehavior(new StubAuthorizer(notFoundPolicy: policy), cp, pe);
        var result = await behavior.Handle(
            new TestQuery(Guid.NewGuid()),
            _ => Task.FromResult<ErrorOr<TestDto>>(Error.NotFound("Submission.NotFound", "Submission not found.")),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(expectedType);
        result.FirstError.Code.Should().Be(expectedCode);
    }

    [Fact]
    public async Task NonNotFoundHandlerError_PassesThrough()
    {
        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext());
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "nope"));

        var behavior = CreateBehavior(new StubAuthorizer(notFoundPolicy: NotFoundPolicy.MaskAsForbidden), cp, pe);
        var expectedError = Error.Failure("Db.Error", "boom");
        var result = await behavior.Handle(
            new TestQuery(Guid.NewGuid()),
            _ => Task.FromResult<ErrorOr<TestDto>>(expectedError),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Should().Be(expectedError);
    }
}
