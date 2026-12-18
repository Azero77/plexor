using AlphaZero.Modules.Courses.Application.Courses.Commands.Plans;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class AddPlanCommandHandlerTests
{
    private readonly ICourseRepository _courseRepository;
    private readonly IPrincipalLookupService _principalLookupService;
    private readonly ILogger<AddPlanCommandHandler> _logger;
    private readonly Course _freshCourse;

    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();

    public AddPlanCommandHandlerTests()
    {
        _courseRepository = Substitute.For<ICourseRepository>();
        _principalLookupService = Substitute.For<IPrincipalLookupService>();
        _logger = Substitute.For<ILogger<AddPlanCommandHandler>>();

        _freshCourse = Course.Create(CourseId, TenantId, "Title", null, Guid.NewGuid()).Value;
        var builder = Substitute.For<ICourseQueryBuilder>();
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(_freshCourse);
        _courseRepository.Query(CourseId).Returns(builder);
        _courseRepository.IsPrincipalInUseAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public void Validator_Should_RejectEmptyPrincipalId_ForBothWindowedAndNullWindowPlans(int? windowDays)
    {
        var validator = new AddPlanCommandValidator();

        var result = validator.Validate(new AddPlanCommand(CourseId, "Plan", Guid.Empty, windowDays));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(AddPlanCommand.PrincipalId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public async Task Handle_Should_ValidatePrincipal_And_AddPlan_WhenActivePrincipalExists(int? windowDays)
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: true, IsDeleted: false, TenantId));

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Plan", PrincipalId, windowDays), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var plan = _freshCourse.Plans.Should().ContainSingle().Subject;
        plan.PrincipalId.Should().Be(PrincipalId);
        plan.AccessWindowDays.Should().Be(windowDays);
        _courseRepository.Received(1).Update(_freshCourse);
    }

    [Fact]
    public async Task Handle_Should_RejectMissingPrincipal()
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: false, IsDeleted: false, Guid.Empty));

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Windowed", PrincipalId, AccessWindowDays: 30), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.NotFound");
        _freshCourse.Plans.Should().BeEmpty();
        _courseRepository.DidNotReceive().Update(Arg.Any<Course>());
    }

    [Fact]
    public async Task Handle_Should_RejectGlobalPrincipal()
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: true, IsDeleted: false, Guid.Empty));

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Windowed", PrincipalId, AccessWindowDays: 30), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.NotFound");
        _freshCourse.Plans.Should().BeEmpty();
        _courseRepository.DidNotReceive().Update(Arg.Any<Course>());
    }

    [Fact]
    public async Task Handle_Should_RejectRetiredPrincipal()
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: true, IsDeleted: true, TenantId));

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Windowed", PrincipalId, AccessWindowDays: 30), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.Deleted");
        _freshCourse.Plans.Should().BeEmpty();
        _courseRepository.DidNotReceive().Update(Arg.Any<Course>());
    }

    [Fact]
    public async Task Handle_Should_RejectForeignTenantPrincipal()
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: true, IsDeleted: false, Guid.NewGuid()));

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Windowed", PrincipalId, AccessWindowDays: 30), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.NotFound");
        _freshCourse.Plans.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_RejectDuplicatePrincipalAcrossPlans()
    {
        _principalLookupService.GetPrincipalStatusAsync(PrincipalId, TenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(PrincipalId, Exists: true, IsDeleted: false, TenantId));
        _courseRepository.IsPrincipalInUseAsync(PrincipalId, Arg.Any<CancellationToken>()).Returns(true);

        var result = await new AddPlanCommandHandler(_courseRepository, _principalLookupService, _logger)
            .Handle(new AddPlanCommand(CourseId, "Second Plan", PrincipalId, AccessWindowDays: 30), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.PlanPrincipalExists");
        _freshCourse.Plans.Should().BeEmpty();
    }
}
