using AlphaZero.Modules.Courses.Application;
using AlphaZero.Modules.Courses.Application.Courses;
using AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeCourseResource;
using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Consumers;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class AuthorizeCourseResourceQueryHandlerTests
{
    private readonly ICourseResourceQueryService _resourceQuery = Substitute.For<ICourseResourceQueryService>();
    private readonly IEnrollmentQueryService _enrollmentQuery = Substitute.For<IEnrollmentQueryService>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly AuthorizeCourseResourceQueryHandler _handler;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _resourceId = Guid.NewGuid();
    private readonly Guid _courseAssetId = Guid.NewGuid();
    private readonly Guid _externalId = Guid.NewGuid();

    public AuthorizeCourseResourceQueryHandlerTests()
    {
        _handler = new AuthorizeCourseResourceQueryHandler(_resourceQuery, _enrollmentQuery, _policyEvaluator);

        var arn = ResourceArn.ForVideo(_tenantId, _externalId);
        _resourceQuery.GetResourceAuthorizationInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new CourseResourceAuthorizationInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                _courseAssetId, _courseId, _tenantId, CourseAssetState.Available,
                arn, ResourceType.Video, IsPreview: false));

        _enrollmentQuery.HasActiveEnrollmentAsync(_tenantId, _userId, _courseId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Result.Success);
    }

    private AuthorizeCourseResourceQuery ValidQuery() =>
        new(_tenantId, _userId, "TenantUser", _courseId, _resourceId, nameof(ResourceType.Video));

    private static void AssertDeniedWithNoPartialData(AuthorizeCourseResourceResponse resp, string expectedError)
    {
        resp.Allowed.Should().BeFalse();
        resp.ErrorCode.Should().Be(expectedError);
        resp.CourseAssetId.Should().BeNull();
        resp.ExternalResourceId.Should().BeNull();
        resp.CanonicalResourceArn.Should().BeNull();
        resp.SectionId.Should().BeNull();
        resp.CurriculumItemId.Should().BeNull();
    }

    [Fact]
    public async Task Handle_ShouldAllow_AndCheckLessonArn_WhenAllChecksPass()
    {
        var result = await _handler.Handle(ValidQuery(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeTrue();
        result.Value.ErrorCode.Should().BeNull();
        result.Value.CourseAssetId.Should().Be(_courseAssetId);
        result.Value.ExternalResourceId.Should().Be(_externalId);
        result.Value.CanonicalResourceArn.Should().Be(ResourceArn.ForVideo(_tenantId, _externalId).ToString());
        result.Value.SectionId.Should().Be(_sectionId);
        result.Value.CurriculumItemId.Should().Be(_itemId);

        var expectedLesson = ResourceArn.ForLesson(_tenantId, _courseId, _sectionId, _itemId);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.Id == _userId &&
            c.TenantId == _tenantId &&
            c.AuthenticationMethod == "TenantUser" &&
            c.RequiredPermission == CoursesPermissions.View &&
            c.ResourcePath == expectedLesson.ResourcePath &&
            c.ResourceType == expectedLesson.Service));
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenTenantMissing()
    {
        var result = await _handler.Handle(ValidQuery() with { TenantId = Guid.Empty }, CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "Tenant.Required");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenUserMissing()
    {
        var result = await _handler.Handle(ValidQuery() with { UserId = null }, CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "Identity.Unauthorized");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenResourceTypeMismatches()
    {
        var result = await _handler.Handle(ValidQuery() with { ExpectedResourceType = nameof(ResourceType.Document) }, CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "CourseResource.TypeMismatch");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenAssetNotInCourseOrTenant()
    {
        var arn = ResourceArn.ForVideo(_tenantId, _externalId);
        _resourceQuery.GetResourceAuthorizationInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new CourseResourceAuthorizationInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                _courseAssetId, Guid.NewGuid(), _tenantId, CourseAssetState.Available,
                arn, ResourceType.Video, IsPreview: false));

        var result = await _handler.Handle(ValidQuery(), CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "CourseAsset.WrongCourse");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenAssetNotAvailable()
    {
        var arn = ResourceArn.ForVideo(_tenantId, _externalId);
        _resourceQuery.GetResourceAuthorizationInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new CourseResourceAuthorizationInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, CourseStatus.Published,
                _courseAssetId, _courseId, _tenantId, CourseAssetState.Pending,
                arn, ResourceType.Video, IsPreview: false));

        var result = await _handler.Handle(ValidQuery(), CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "CourseAsset.NotAvailable");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenEnrollmentNotActive()
    {
        _enrollmentQuery.HasActiveEnrollmentAsync(_tenantId, _userId, _courseId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _handler.Handle(ValidQuery(), CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "Enrollment.Required");
    }

    [Fact]
    public async Task Handle_ShouldDeny_WhenPolicyEvaluatorDenies()
    {
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Denied"));

        var result = await _handler.Handle(ValidQuery(), CancellationToken.None);
        AssertDeniedWithNoPartialData(result.Value, "Access.Denied");
    }

    [Fact]
    public async Task Consumer_ShouldFailClosed_WhenModuleThrows()
    {
        var module = Substitute.For<ICoursesModule>();
        module.Send(Arg.Any<AuthorizeCourseResourceQuery>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        var consumer = new AuthorizeCourseResourceRequestConsumer(
            module, NullLogger<AuthorizeCourseResourceRequestConsumer>.Instance);

        var ctx = Substitute.For<ConsumeContext<AuthorizeCourseResourceRequest>>();
        ctx.Message.Returns(new AuthorizeCourseResourceRequest(
            _tenantId, _userId, "TenantUser", _courseId, _resourceId, "Video"));
        ctx.CancellationToken.Returns(CancellationToken.None);

        AuthorizeCourseResourceResponse? sent = null;
        ctx.RespondAsync(Arg.Do<AuthorizeCourseResourceResponse>(r => sent = r))
            .Returns(Task.CompletedTask);

        await consumer.Consume(ctx);

        sent.Should().NotBeNull();
        AssertDeniedWithNoPartialData(sent!, "CourseResource.AuthorizationError");
    }
}
