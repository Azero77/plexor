using AlphaZero.Modules.Courses.Application.Courses;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class IssueLearnPlaybackTicketTests
{
    private readonly ICourseRepository _courseRepository = Substitute.For<ICourseRepository>();
    private readonly IEnrollmentRepository _enrollments = Substitute.For<IEnrollmentRepository>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly IPlaybackTicketSigner _ticketSigner = Substitute.For<IPlaybackTicketSigner>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAuthorizationContextProvider _authProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IDeviceProvider _deviceProvider = Substitute.For<IDeviceProvider>();

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _resourceId = Guid.NewGuid();
    private readonly Guid _courseAssetId = Guid.NewGuid();
    private readonly Guid _videoId = Guid.NewGuid();

    public IssueLearnPlaybackTicketTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
        _deviceProvider.GetDeviceId().Returns("device-abc");
        _authProvider.Get(Arg.Any<CancellationToken>()).Returns(new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = "TenantUser"
        });
        _enrollments.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId).Value);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);
        _ticketSigner.GenerateTicket(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<TimeSpan?>(), Arg.Any<string?>())
            .Returns("signed.ticket");
    }

    private void SetupResource(
        CourseStatus status = CourseStatus.Published,
        ResourceType type = ResourceType.Video,
        bool isPreview = false,
        CourseAssetState state = CourseAssetState.Available)
    {
        var arn = type == ResourceType.Document
            ? ResourceArn.ForDocument(_tenantId, _videoId)
            : ResourceArn.ForVideo(_tenantId, _videoId);

        _courseRepository.GetResourceAuthorizationInfoAsync(_tenantId, _courseId, _resourceId, Arg.Any<CancellationToken>())
            .Returns(new CourseResourceAuthorizationInfoDto(
                _resourceId, _itemId, _sectionId, _courseId, status,
                _courseAssetId, _courseId, _tenantId, state, arn, type, isPreview));
    }

    [Fact]
    public async Task LearnTicket_ShouldMint120sTicket_BoundToLessonAndExternalVideoId()
    {
        SetupResource();
        var handler = new IssueLearnPlaybackTicketCommandHandler(
            _courseRepository, _enrollments, _policyEvaluator, _ticketSigner, _tenantProvider, _authProvider, _deviceProvider);

        var result = await handler.Handle(new IssueLearnPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Ticket.Should().Be("signed.ticket");
        result.Value.VideoId.Should().Be(_videoId);
        result.Value.ExpiresInSeconds.Should().Be(120);

        var expectedLesson = ResourceArn.ForLesson(_tenantId, _courseId, _sectionId, _itemId);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == CoursesPermissions.View &&
            c.ResourcePath == expectedLesson.ResourcePath));

        _ticketSigner.Received(1).GenerateTicket(
            _tenantId, _userId, _videoId, TimeSpan.FromSeconds(120), "device-abc");
    }

    [Fact]
    public async Task LearnTicket_ShouldDeny_WhenNotEnrolled()
    {
        SetupResource();
        _enrollments.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        var handler = new IssueLearnPlaybackTicketCommandHandler(
            _courseRepository, _enrollments, _policyEvaluator, _ticketSigner, _tenantProvider, _authProvider, _deviceProvider);

        var result = await handler.Handle(new IssueLearnPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Enrollment.Required");
    }

    [Fact]
    public async Task LearnTicket_ShouldSucceed_WhenAccessExpiresOnIsPast_BecauseIdentityEnforcesExpiry()
    {
        SetupResource();
        var enrollment = Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId, DateTime.UtcNow.AddMinutes(-5)).Value;
        _enrollments.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(enrollment);
        var handler = new IssueLearnPlaybackTicketCommandHandler(
            _courseRepository, _enrollments, _policyEvaluator, _ticketSigner, _tenantProvider, _authProvider, _deviceProvider);

        var result = await handler.Handle(new IssueLearnPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Ticket.Should().Be("signed.ticket");
    }

    [Fact]
    public async Task PreviewTicket_ShouldMintAnonymous120sTicket_WithEmptyUserId_WithoutIamOrEnrollment()
    {
        SetupResource(status: CourseStatus.Published, type: ResourceType.Video, isPreview: true);
        var handler = new IssuePreviewPlaybackTicketCommandHandler(
            _courseRepository, _ticketSigner, _tenantProvider, _deviceProvider);

        var result = await handler.Handle(new IssuePreviewPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.VideoId.Should().Be(_videoId);
        result.Value.ExpiresInSeconds.Should().Be(120);
        _ticketSigner.Received(1).GenerateTicket(
            _tenantId, Guid.Empty, _videoId, TimeSpan.FromSeconds(120), "device-abc");
    }

    [Fact]
    public async Task PreviewTicket_ShouldReject_UnpublishedCourse()
    {
        SetupResource(status: CourseStatus.Draft, type: ResourceType.Video, isPreview: true);
        var handler = new IssuePreviewPlaybackTicketCommandHandler(
            _courseRepository, _ticketSigner, _tenantProvider, _deviceProvider);

        var result = await handler.Handle(new IssuePreviewPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NotPublished");
    }

    [Fact]
    public async Task PreviewTicket_ShouldReject_NonPreviewResource()
    {
        SetupResource(status: CourseStatus.Published, type: ResourceType.Video, isPreview: false);
        var handler = new IssuePreviewPlaybackTicketCommandHandler(
            _courseRepository, _ticketSigner, _tenantProvider, _deviceProvider);

        var result = await handler.Handle(new IssuePreviewPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CurriculumResource.NotPreview");
    }

    [Fact]
    public async Task PreviewTicket_ShouldReject_NonVideoResource()
    {
        SetupResource(status: CourseStatus.Published, type: ResourceType.Document, isPreview: true);
        var handler = new IssuePreviewPlaybackTicketCommandHandler(
            _courseRepository, _ticketSigner, _tenantProvider, _deviceProvider);

        var result = await handler.Handle(new IssuePreviewPlaybackTicketCommand(_courseId, _resourceId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("CurriculumItem.NoVideo");
    }
}
