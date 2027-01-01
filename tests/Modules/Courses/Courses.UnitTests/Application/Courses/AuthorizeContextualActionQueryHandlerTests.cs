using AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeContextualAction;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class AuthorizeContextualActionQueryHandlerTests
{
    private readonly ICourseResourceQueryService _resourceQuery = Substitute.For<ICourseResourceQueryService>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly AuthorizeContextualActionQueryHandler _handler;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _videoId = Guid.NewGuid();

    public AuthorizeContextualActionQueryHandlerTests()
    {
        _handler = new AuthorizeContextualActionQueryHandler(_resourceQuery, _policyEvaluator);

        _resourceQuery.CourseExistsInTenantAsync(_tenantId, _courseId, Arg.Any<CancellationToken>())
            .Returns(true);
        _resourceQuery.HasActiveCourseAssetAsync(_tenantId, _courseId, Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _resourceQuery.IsAssetSharedAcrossCoursesAsync(_tenantId, Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Result.Success);
    }

    private AuthorizeContextualActionRequest ValidRequest(
        string? contextArn = null,
        string? targetArn = null,
        string permission = "video:Edit",
        bool isMutating = false) =>
        new(
            _tenantId,
            _userId,
            "Principal",
            contextArn ?? ResourceArn.ForCourse(_tenantId, _courseId).ToString(),
            targetArn,
            permission,
            isMutating);

    [Fact]
    public async Task Handle_ShouldAllow_OnCreateWithValidCourseContext()
    {
        var result = await _handler.Handle(new AuthorizeContextualActionQuery(ValidRequest(permission: "video:Upload")), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeTrue();
        result.Value.ErrorCode.Should().BeNull();
        result.Value.IsSharedAcrossContainers.Should().BeFalse();

        var expectedCourse = ResourceArn.ForCourse(_tenantId, _courseId);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.Id == _userId &&
            c.TenantId == _tenantId &&
            c.RequiredPermission == "video:Upload" &&
            c.ResourcePath == expectedCourse.ResourcePath));
    }

    [Theory]
    [InlineData("lesson")]
    [InlineData("subject")]
    [InlineData("video")]
    public async Task Handle_ShouldDeny_WhenContextArnIsNotACourseContainer(string kind)
    {
        var badArn = kind switch
        {
            "lesson" => ResourceArn.ForLesson(_tenantId, _courseId, Guid.NewGuid(), Guid.NewGuid()).ToString(),
            "subject" => ResourceArn.ForSubject(_tenantId, Guid.NewGuid()).ToString(),
            _ => ResourceArn.ForVideo(_tenantId, _videoId).ToString()
        };

        var result = await _handler.Handle(new AuthorizeContextualActionQuery(ValidRequest(contextArn: badArn)), CancellationToken.None);

        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Access.Denied");
        await _policyEvaluator.DidNotReceive().Authorize(Arg.Any<AuthorizationContext>());
    }

    [Fact]
    public async Task Handle_ShouldDeny_WithoutProbingShared_WhenPermissionDenied()
    {
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.ExplicitDeny", "Explicit deny"));

        var target = ResourceArn.ForVideo(_tenantId, _videoId).ToString();
        var result = await _handler.Handle(
            new AuthorizeContextualActionQuery(ValidRequest(targetArn: target, isMutating: true)),
            CancellationToken.None);

        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Access.Denied");
        result.Value.IsSharedAcrossContainers.Should().BeFalse();
        await _resourceQuery.DidNotReceive().CourseExistsInTenantAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _resourceQuery.DidNotReceive().HasActiveCourseAssetAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>());
        await _resourceQuery.DidNotReceive().IsAssetSharedAcrossCoursesAsync(
            Arg.Any<Guid>(), Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ShouldDeny_WithoutProbingShared_WhenMembershipMissingOrArchived()
    {
        var target = ResourceArn.ForVideo(_tenantId, _videoId);
        _resourceQuery.HasActiveCourseAssetAsync(_tenantId, _courseId, target, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _handler.Handle(
            new AuthorizeContextualActionQuery(ValidRequest(targetArn: target.ToString(), isMutating: true)),
            CancellationToken.None);

        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Access.Denied");
        result.Value.IsSharedAcrossContainers.Should().BeFalse();
        await _resourceQuery.DidNotReceive().IsAssetSharedAcrossCoursesAsync(
            Arg.Any<Guid>(), Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ShouldReturnSharedAcrossContainers_WhenMutatingSharedAssetAfterPermissionAndMembershipPass()
    {
        var target = ResourceArn.ForVideo(_tenantId, _videoId);
        _resourceQuery.IsAssetSharedAcrossCoursesAsync(_tenantId, target, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await _handler.Handle(
            new AuthorizeContextualActionQuery(ValidRequest(targetArn: target.ToString(), isMutating: true)),
            CancellationToken.None);

        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Resource.SharedAcrossContainers");
        result.Value.IsSharedAcrossContainers.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_ShouldAllow_WhenReadingSharedAsset()
    {
        var target = ResourceArn.ForVideo(_tenantId, _videoId);
        _resourceQuery.IsAssetSharedAcrossCoursesAsync(_tenantId, target, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await _handler.Handle(
            new AuthorizeContextualActionQuery(ValidRequest(targetArn: target.ToString(), permission: "video:View", isMutating: false)),
            CancellationToken.None);

        result.Value.Allowed.Should().BeTrue();
        await _resourceQuery.DidNotReceive().CourseExistsInTenantAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _resourceQuery.DidNotReceive().IsAssetSharedAcrossCoursesAsync(
            Arg.Any<Guid>(), Arg.Any<ResourceArn>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenCourseDoesNotExistInTenant()
    {
        _resourceQuery.CourseExistsInTenantAsync(_tenantId, _courseId, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _handler.Handle(new AuthorizeContextualActionQuery(ValidRequest()), CancellationToken.None);

        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Access.Denied");
    }
}
