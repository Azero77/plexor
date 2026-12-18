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

public class PlanCommandHandlerTests
{
    private readonly ICourseRepository _courseRepository;
    private readonly IPrincipalLookupService _principalLookupService;
    private readonly ILogger<AddPlanCommandHandler> _addLogger;
    private readonly ILogger<UpdatePlanCommandHandler> _updateLogger;
    private readonly ILogger<RemovePlanCommandHandler> _removeLogger;
    private readonly AddPlanCommandHandler _addHandler;
    private readonly UpdatePlanCommandHandler _updateHandler;
    private readonly RemovePlanCommandHandler _removeHandler;

    public PlanCommandHandlerTests()
    {
        _courseRepository = Substitute.For<ICourseRepository>();
        _principalLookupService = Substitute.For<IPrincipalLookupService>();
        _addLogger = Substitute.For<ILogger<AddPlanCommandHandler>>();
        _updateLogger = Substitute.For<ILogger<UpdatePlanCommandHandler>>();
        _removeLogger = Substitute.For<ILogger<RemovePlanCommandHandler>>();
        _addHandler = new AddPlanCommandHandler(_courseRepository, _principalLookupService, _addLogger);
        _updateHandler = new UpdatePlanCommandHandler(_courseRepository, _updateLogger);
        _removeHandler = new RemovePlanCommandHandler(_courseRepository, _removeLogger);

        _courseRepository.IsPrincipalInUseAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(false);
    }

    private void SetupQuery(Guid courseId, Course? course)
    {
        var builder = Substitute.For<ICourseQueryBuilder>();
        _courseRepository.Query(courseId).Returns(builder);
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(course);
    }

    private void SetupValidPrincipal(Guid principalId, Guid tenantId)
    {
        _principalLookupService.GetPrincipalStatusAsync(principalId, tenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(principalId, Exists: true, IsDeleted: false, tenantId));
    }

    private static Course NewCourse(Guid tenantId)
        => Course.Create(Guid.NewGuid(), tenantId, "Title", "Desc", Guid.NewGuid()).Value;

    // ---- AddPlan ----

    [Fact]
    public async Task AddPlan_Should_Fail_WhenCourseDoesNotExist()
    {
        var courseId = Guid.NewGuid();
        SetupQuery(courseId, null);
        var command = new AddPlanCommand(courseId, "Standard", Guid.NewGuid());

        var result = await _addHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NotFound");
        _courseRepository.DidNotReceiveWithAnyArgs().Update(default!);
    }

    [Fact]
    public async Task AddPlan_Should_AddPlan_AndUpdateCourse_WhenNameAndPrincipalAreValid()
    {
        var course = NewCourse(Guid.NewGuid());
        SetupQuery(course.Id, course);
        var principalId = Guid.NewGuid();
        SetupValidPrincipal(principalId, course.TenantId);
        var command = new AddPlanCommand(course.Id, "Standard", principalId);

        var result = await _addHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var plan = course.Plans.Should().ContainSingle().Subject;
        result.Value.Should().Be(plan.Id);
        plan.Name.Should().Be("Standard");
        plan.PrincipalId.Should().Be(principalId);
        _courseRepository.Received(1).Update(course);
    }

    [Fact]
    public async Task AddPlan_Should_ReturnConflict_WhenNameAlreadyExists()
    {
        var course = NewCourse(Guid.NewGuid());
        course.AddPlan("Standard", Guid.NewGuid());
        SetupQuery(course.Id, course);
        var principalId = Guid.NewGuid();
        SetupValidPrincipal(principalId, course.TenantId);
        var command = new AddPlanCommand(course.Id, "standard", principalId);

        var result = await _addHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.PlanExists");
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        course.Plans.Should().ContainSingle("the duplicate plan must not be added");
        _courseRepository.DidNotReceiveWithAnyArgs().Update(default!);
    }

    [Fact]
    public async Task AddPlan_Should_AddWindowedPlan_WithCallerPrincipal()
    {
        var course = NewCourse(Guid.NewGuid());
        SetupQuery(course.Id, course);
        var principalId = Guid.NewGuid();
        SetupValidPrincipal(principalId, course.TenantId);

        var command = new AddPlanCommand(course.Id, "30-Day Pass", principalId, AccessWindowDays: 30);

        var result = await _addHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var plan = course.Plans.Should().ContainSingle().Subject;
        result.Value.Should().Be(plan.Id);
        plan.Name.Should().Be("30-Day Pass");
        plan.PrincipalId.Should().Be(principalId);
        plan.AccessWindowDays.Should().Be(30);
        _courseRepository.Received(1).Update(course);
    }

    // ---- UpdatePlan ----

    [Fact]
    public async Task UpdatePlan_Should_Fail_WhenCourseDoesNotExist()
    {
        var courseId = Guid.NewGuid();
        SetupQuery(courseId, null);
        var command = new UpdatePlanCommand(courseId, Guid.NewGuid(), "Renamed");

        var result = await _updateHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NotFound");
        _courseRepository.DidNotReceiveWithAnyArgs().Update(default!);
    }

    [Fact]
    public async Task UpdatePlan_Should_Fail_WhenPlanDoesNotExist()
    {
        var course = NewCourse(Guid.NewGuid());
        SetupQuery(course.Id, course);
        var command = new UpdatePlanCommand(course.Id, Guid.NewGuid(), "Renamed");

        var result = await _updateHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.Plan");
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task UpdatePlan_Should_RenameAndKeepPrincipal_WhenPlanExists()
    {
        var course = NewCourse(Guid.NewGuid());
        var originalPrincipalId = Guid.NewGuid();
        var plan = course.AddPlan("Standard", originalPrincipalId).Value;
        SetupQuery(course.Id, course);
        var command = new UpdatePlanCommand(course.Id, plan.Id, "Premium", AccessWindowDays: 60);

        var result = await _updateHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        plan.Name.Should().Be("Premium");
        plan.PrincipalId.Should().Be(originalPrincipalId);
        plan.AccessWindowDays.Should().Be(60);
        course.Plans.Should().ContainSingle();
        _courseRepository.Received(1).Update(course);
    }

    // ---- RemovePlan ----

    [Fact]
    public async Task RemovePlan_Should_Fail_WhenCourseDoesNotExist()
    {
        var courseId = Guid.NewGuid();
        SetupQuery(courseId, null);
        var command = new RemovePlanCommand(courseId, Guid.NewGuid());

        var result = await _removeHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NotFound");
        _courseRepository.DidNotReceiveWithAnyArgs().Update(default!);
    }

    [Fact]
    public async Task RemovePlan_Should_Fail_WhenPlanDoesNotExist()
    {
        var course = NewCourse(Guid.NewGuid());
        SetupQuery(course.Id, course);
        var command = new RemovePlanCommand(course.Id, Guid.NewGuid());

        var result = await _removeHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.Plan");
        course.Plans.Should().BeEmpty();
    }

    [Fact]
    public async Task RemovePlan_Should_RemoveExistingPlan()
    {
        var course = NewCourse(Guid.NewGuid());
        var plan = course.AddPlan("Standard", Guid.NewGuid()).Value;
        SetupQuery(course.Id, course);
        var command = new RemovePlanCommand(course.Id, plan.Id);

        var result = await _removeHandler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        course.Plans.Should().BeEmpty();
    }
}
