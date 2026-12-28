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

public class IssuePlaybackTicketCommandHandlerTests
{
    private readonly ICourseResourceQueryService _courseResourceQueryService;
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly IPlaybackTicketSigner _ticketSigner;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IDeviceProvider _deviceProvider;
    private readonly IssuePlaybackTicketCommandHandler _handler;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _sectionId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly Guid _curriculumResourceId = Guid.NewGuid();

    // Layer 2 (pool asset) and Layer 1 (external video) are two DIFFERENT identities.
    private readonly Guid _courseAssetId = Guid.NewGuid();
    private readonly Guid _externalVideoId = Guid.NewGuid();

    public IssuePlaybackTicketCommandHandlerTests()
    {
        _courseResourceQueryService = Substitute.For<ICourseResourceQueryService>();
        _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
        _ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _authorizationContextProvider = Substitute.For<IAuthorizationContextProvider>();
        _deviceProvider = Substitute.For<IDeviceProvider>();

        _tenantProvider.GetTenant().Returns(_tenantId);
        _deviceProvider.GetDeviceId().Returns("device-fp-123");

        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = "Bearer"
        };
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>()).Returns(authContext);

        // Default to active enrollment for happy-path tests.
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId).Value);

        _handler = new IssuePlaybackTicketCommandHandler(
            _ticketSigner,
            _tenantProvider,
            _authorizationContextProvider,
            _deviceProvider,
            _courseResourceQueryService,
            _enrollmentRepository);
    }

    private CourseResourceDetailsDto SetupValidVideoDetails()
    {
        // Layer 2 (pool asset) and Layer 1 (external video) are two DIFFERENT identities,
        // so the ticket must carry _externalVideoId, never _courseAssetId.
        var details = new CourseResourceDetailsDto(
            _curriculumResourceId,
            _itemId,
            _sectionId,
            _courseId,
            _courseAssetId,
            ResourceArn.ForVideo(_tenantId, _externalVideoId),
            ResourceType.Video);

        _courseResourceQueryService.GetResourceDetailsAsync(_courseId, _curriculumResourceId, Arg.Any<CancellationToken>())
            .Returns(details);

        return details;
    }

    [Fact]
    public async Task Handle_ShouldReturnTicketWithExternalVideoId_WhenResourceIsValidVideoAndStudentEnrolled()
    {
        SetupValidVideoDetails();

        _ticketSigner.GenerateTicket(
                _tenantId, _userId, _courseId, _itemId, _externalVideoId, Arg.Any<TimeSpan?>(), Arg.Any<string?>())
            .Returns("valid.playback.ticket");

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Ticket.Should().Be("valid.playback.ticket");
        result.Value.VideoId.Should().Be(_externalVideoId);
        result.Value.VideoId.Should().NotBe(_courseAssetId);
        result.Value.ExpiresInSeconds.Should().Be(120);
    }

    [Fact]
    public async Task Handle_ShouldSignTicketWithTrueExternalVideoId_NotCourseAssetId()
    {
        SetupValidVideoDetails();

        _ticketSigner.GenerateTicket(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(),
                Arg.Any<TimeSpan?>(), Arg.Any<string?>())
            .Returns("ticket");

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        await _handler.Handle(command, CancellationToken.None);

        _ = _ticketSigner.Received().GenerateTicket(
            _tenantId,
            _userId,
            _courseId,
            _itemId,
            _externalVideoId,
            Arg.Any<TimeSpan?>(),
            Arg.Any<string?>());
    }

    [Fact]
    public async Task Handle_ShouldBypassEnrollment_WhenCanBypassEnrollmentIsTrue()
    {
        SetupValidVideoDetails();
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        _ticketSigner.GenerateTicket(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(),
                Arg.Any<TimeSpan?>(), Arg.Any<string?>())
            .Returns("staff.preview.ticket");

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId, CanBypassEnrollment: true);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Ticket.Should().Be("staff.preview.ticket");
        await _enrollmentRepository.DidNotReceive()
            .GetByStudentAndCourseAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ShouldReturnForbidden_WhenStudentIsNotEnrolled()
    {
        SetupValidVideoDetails();
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Enrollment.Required");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenEnrollmentIsSuspended()
    {
        SetupValidVideoDetails();
        var enrollment = Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId).Value;
        enrollment.Suspend("refund").IsError.Should().BeFalse();
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(enrollment);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Enrollment.Suspended");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenEnrollmentIsExpired()
    {
        SetupValidVideoDetails();
        var enrollment = Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId).Value;
        enrollment.MarkExpired().IsError.Should().BeFalse();
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(enrollment);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Enrollment.Expired");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenEnrollmentIsInactive()
    {
        SetupValidVideoDetails();
        var enrollment = Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId).Value;
        enrollment.Deactivate().IsError.Should().BeFalse();
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(enrollment);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Enrollment.NotActive");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenEnrollmentAccessWindowElapsed()
    {
        SetupValidVideoDetails();
        var enrollment = Enrollment.Create(Guid.NewGuid(), _tenantId, _userId, _courseId, DateTime.UtcNow.AddMinutes(-5)).Value;
        _enrollmentRepository.GetByStudentAndCourseAsync(_userId, _courseId, Arg.Any<CancellationToken>())
            .Returns(enrollment);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Enrollment.AccessWindowElapsed");
    }

    [Fact]
    public async Task Handle_ShouldReturnNotFound_WhenSectionIdDoesNotMatchResource()
    {
        SetupValidVideoDetails();

        var command = new IssuePlaybackTicketCommand(_courseId, Guid.NewGuid(), _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("CurriculumResource.NotFound");
    }

    [Fact]
    public async Task Handle_ShouldReturnNotFound_WhenItemIdDoesNotMatchResource()
    {
        SetupValidVideoDetails();

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, Guid.NewGuid(), _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("CurriculumResource.NotFound");
    }

    [Fact]
    public async Task Handle_ShouldReturnForbidden_WhenAuthorizationContextMissing()
    {
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(Error.Forbidden());

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public async Task Handle_ShouldReturnNotFound_WhenResourceNotFound()
    {
        _courseResourceQueryService.GetResourceDetailsAsync(_courseId, _curriculumResourceId, Arg.Any<CancellationToken>())
            .Returns((CourseResourceDetailsDto?)null);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("CurriculumResource.NotFound");
    }

    [Fact]
    public async Task Handle_ShouldReturnValidation_WhenResourceIsNotAVideo()
    {
        var details = new CourseResourceDetailsDto(
            _curriculumResourceId, _itemId, _sectionId, _courseId, _courseAssetId,
            ResourceArn.ForDocument(_tenantId, Guid.NewGuid()), ResourceType.Document);

        _courseResourceQueryService.GetResourceDetailsAsync(_courseId, _curriculumResourceId, Arg.Any<CancellationToken>())
            .Returns(details);
        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("CurriculumItem.NoVideo");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenTenantIsMissing()
    {
        SetupValidVideoDetails();

        _tenantProvider.GetTenant().Returns((Guid?)null);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Required");
    }

    [Fact]
    public async Task Handle_ShouldReturnConflict_WhenTenantIsEmpty()
    {
        SetupValidVideoDetails();

        _tenantProvider.GetTenant().Returns(Guid.Empty);

        var command = new IssuePlaybackTicketCommand(_courseId, _sectionId, _itemId, _curriculumResourceId);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Required");
    }
}
