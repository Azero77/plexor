using AlphaZero.Modules.Courses.Application.Courses.Queries.ListCourses;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Validators;

public class ListCoursesQueryValidatorTests
{
    private readonly ListCoursesQueryValidator _validator = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Draft")]
    [InlineData("underreview")]
    [InlineData("APPROVED")]
    [InlineData("Published")]
    [InlineData("archived")]
    public void Validate_Should_Succeed_ForValidStatus(string? status)
    {
        var query = new ListCoursesQuery(null, 1, 10, status);
        var result = _validator.Validate(query);
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("Invalid")]
    [InlineData("Pending")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("99")]
    public void Validate_Should_Fail_ForInvalidStatus(string status)
    {
        var query = new ListCoursesQuery(null, 1, 10, status);
        var result = _validator.Validate(query);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(ListCoursesQuery.Status));
    }
}
