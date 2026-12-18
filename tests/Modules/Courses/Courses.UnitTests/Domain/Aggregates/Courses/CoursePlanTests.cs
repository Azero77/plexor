using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Domain.Aggregates.Courses;

public class CoursePlanTests
{
    private static Course CreateCourse()
        => Course.Create(Guid.NewGuid(), Guid.NewGuid(), "Math 101", "Basics", Guid.NewGuid()).Value;

    [Fact]
    public void AddPlan_Should_RejectEmptyPrincipalId()
    {
        var course = CreateCourse();

        var result = course.AddPlan("Standard", Guid.Empty, accessWindowDays: 30);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.PlanPrincipalId");
        course.Plans.Should().BeEmpty();
    }

    [Fact]
    public void AddPlan_Should_RejectDuplicatePrincipalId_EvenWhenPreviousPlanWasRemoved()
    {
        var course = CreateCourse();
        var principalId = Guid.NewGuid();
        var first = course.AddPlan("Plan A", principalId).Value;
        course.RemovePlan(first.Id).IsError.Should().BeFalse();

        var second = course.AddPlan("Plan B", principalId);

        second.IsError.Should().BeTrue();
        second.FirstError.Code.Should().Be("Course.PlanPrincipalExists");
    }

    [Fact]
    public void UpdatePlan_Should_KeepPrincipalImmutable()
    {
        var course = CreateCourse();
        var principalId = Guid.NewGuid();
        var plan = course.AddPlan("Standard", principalId, accessWindowDays: 30).Value;

        var result = course.UpdatePlan(plan.Id, "Standard Extended", accessWindowDays: 60);

        result.IsError.Should().BeFalse();
        plan.Name.Should().Be("Standard Extended");
        plan.AccessWindowDays.Should().Be(60);
        plan.PrincipalId.Should().Be(principalId);
    }
}
