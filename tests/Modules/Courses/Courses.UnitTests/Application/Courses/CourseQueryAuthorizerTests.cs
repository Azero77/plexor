using AlphaZero.Modules.Courses.Application.Courses;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourseOverview;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourseView;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public class CourseQueryAuthorizerTests
{
    [Fact]
    public void GetCourseOverviewQueryAuthorizer_ReturnsDtoTenantId_AndUsesTypedPermission()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var dto = new CourseOverviewDto(
            Guid.NewGuid(),
            courseId,
            "Published",
            "{}",
            null,
            null,
            null,
            "\"etag\"",
            tenantId);
        var authorizer = new GetCourseOverviewQueryAuthorizer();
        var context = new AuthorizationContext
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        };

        authorizer.GetResourceTenantId(dto).Should().Be(tenantId);
        var req = authorizer.GetPreReadRequirement(new GetCourseOverviewQuery(courseId), context);
        req.Should().NotBeNull();
        req!.Value.Permission.Should().Be(CoursesPermissions.OverviewManage);
        req.Value.Resource.Should().Be(ResourceArn.ForCourse(tenantId, courseId));
    }

    [Fact]
    public void GetCourseViewQueryAuthorizer_ReturnsDtoTenantId_AndUsesTypedPermission()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var dto = new CourseViewDto(
            courseId,
            "Course",
            null,
            "Published",
            Guid.NewGuid(),
            "Math",
            null,
            DateTime.UtcNow,
            DateTime.UtcNow,
            0,
            0,
            0,
            [],
            [],
            null,
            tenantId);
        var authorizer = new GetCourseViewQueryAuthorizer();
        var context = new AuthorizationContext
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        };

        authorizer.GetResourceTenantId(dto).Should().Be(tenantId);
        var req = authorizer.GetPreReadRequirement(new GetCourseViewQuery(courseId, Guid.Empty), context);
        req.Should().NotBeNull();
        req!.Value.Permission.Should().Be(CoursesPermissions.View);
        req.Value.Resource.Should().Be(ResourceArn.ForCourse(tenantId, courseId));
    }
}
