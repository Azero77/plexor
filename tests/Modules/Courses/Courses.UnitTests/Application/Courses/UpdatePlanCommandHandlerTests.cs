using AlphaZero.Modules.Courses.Application.Courses.Commands.Plans;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class UpdatePlanCommandHandlerTests
{
    private readonly ICourseRepository _courseRepository;
    private readonly ILogger<UpdatePlanCommandHandler> _logger;
    private readonly Course _course;

    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid PlanId = Guid.NewGuid();
    private static readonly Guid ExistingPrincipalId = Guid.NewGuid();

    public UpdatePlanCommandHandlerTests()
    {
        _courseRepository = Substitute.For<ICourseRepository>();
        _logger = Substitute.For<ILogger<UpdatePlanCommandHandler>>();

        _course = Course.Create(CourseId, TenantId, "Title", null, Guid.NewGuid()).Value;
        _course.AddPlan("Legacy", ExistingPrincipalId, planId: PlanId).Value.Should().NotBeNull();

        var builder = Substitute.For<ICourseQueryBuilder>();
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(_course);
        _courseRepository.Query(CourseId).Returns(builder);
    }

    [Fact]
    public async Task Handle_Should_KeepPrincipalImmutable_WhenUpdatingNameAndWindow()
    {
        var result = await new UpdatePlanCommandHandler(_courseRepository, _logger)
            .Handle(new UpdatePlanCommand(CourseId, PlanId, "Windowed", AccessWindowDays: 60), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var plan = _course.Plans.Single();
        plan.Name.Should().Be("Windowed");
        plan.PrincipalId.Should().Be(ExistingPrincipalId);
        plan.AccessWindowDays.Should().Be(60);
        _courseRepository.Received(1).Update(_course);
    }

    [Fact]
    public async Task Handle_Should_ReturnPlanNotFound_WhenPlanMissing()
    {
        var result = await new UpdatePlanCommandHandler(_courseRepository, _logger)
            .Handle(new UpdatePlanCommand(CourseId, Guid.NewGuid(), "X"), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.Plan");
    }
}
