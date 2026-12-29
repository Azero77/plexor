using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourseOverview;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourseView;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Courses;

public sealed class CoursesQueryAuthorizerTests
{
    private static TenantUserAuthorizationContext Student(Guid id, Guid tenantId) => new()
    {
        Id = id,
        TenantId = tenantId,
        IdentityId = id.ToString(),
        Name = "Student",
        AuthenticationMethod = nameof(AuthenticationMethod.TenantUser)
    };

    private static PrincipalUserAuthorizationContext Staff(Guid id, Guid tenantId) => new()
    {
        Id = id,
        PrincipalId = id,
        TenantId = tenantId,
        Username = "staff",
        Name = "Staff",
        AuthenticationMethod = nameof(AuthenticationMethod.Principal)
    };

    [Fact]
    public async Task GetEnrollment_AllowsOwner_AndMasksNonOwnerAndMissingAsForbidden_WithSingleRead()
    {
        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var enrollment = new EnrollmentDto(Guid.NewGuid(), ownerId, courseId, "Active", 0, 1, 0, DateTime.UtcNow, tenantId);

        var cp = Substitute.For<IAuthorizationContextProvider>();
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "denied"));
        var behavior = new QueryAuthorizationBehavior<GetEnrollmentQuery, EnrollmentDto>(
            [new GetEnrollmentQueryAuthorizer()], cp, pe);

        cp.Get(Arg.Any<CancellationToken>()).Returns(Student(ownerId, tenantId));
        var ownerCalls = 0;
        var ownerResult = await behavior.Handle(new GetEnrollmentQuery(enrollment.Id), _ =>
        {
            ownerCalls++;
            return Task.FromResult<ErrorOr<EnrollmentDto>>(enrollment);
        }, CancellationToken.None);
        ownerCalls.Should().Be(1);
        ownerResult.IsError.Should().BeFalse();

        cp.Get(Arg.Any<CancellationToken>()).Returns(Student(Guid.NewGuid(), tenantId));
        var otherResult = await behavior.Handle(new GetEnrollmentQuery(enrollment.Id), _ =>
            Task.FromResult<ErrorOr<EnrollmentDto>>(enrollment), CancellationToken.None);
        otherResult.IsError.Should().BeTrue();
        otherResult.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var missingResult = await behavior.Handle(new GetEnrollmentQuery(Guid.NewGuid()), _ =>
            Task.FromResult<ErrorOr<EnrollmentDto>>(Error.NotFound("Enrollment.NotFound", "missing")), CancellationToken.None);
        missingResult.IsError.Should().BeTrue();
        missingResult.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public async Task GetEnrollmentAudit_MasksRealAndMissingAsForbiddenForUnauthorized_AndAllowsCourseScopedStaff()
    {
        var tenantId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var payload = new EnrollmentAuditResult(tenantId, courseId, new PagedResult<EnrollmentAuditEntryDto>([], 0, 1, 25));

        var cp = Substitute.For<IAuthorizationContextProvider>();
        var pe = Substitute.For<IPolicyEvaluatorService>();
        var behavior = new QueryAuthorizationBehavior<GetEnrollmentAuditQuery, EnrollmentAuditResult>(
            [new GetEnrollmentAuditQueryAuthorizer()], cp, pe);

        cp.Get(Arg.Any<CancellationToken>()).Returns(Student(Guid.NewGuid(), tenantId));
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "denied"));
        var realCalls = 0;
        var realDenied = await behavior.Handle(new GetEnrollmentAuditQuery(Guid.NewGuid()), _ =>
        {
            realCalls++;
            return Task.FromResult<ErrorOr<EnrollmentAuditResult>>(payload);
        }, CancellationToken.None);
        var missingDenied = await behavior.Handle(new GetEnrollmentAuditQuery(Guid.NewGuid()), _ =>
            Task.FromResult<ErrorOr<EnrollmentAuditResult>>(Error.NotFound("Enrollment.NotFound", "missing")), CancellationToken.None);
        realCalls.Should().Be(1);
        realDenied.FirstError.Type.Should().Be(ErrorType.Forbidden);
        missingDenied.FirstError.Type.Should().Be(ErrorType.Forbidden);

        cp.Get(Arg.Any<CancellationToken>()).Returns(Staff(Guid.NewGuid(), tenantId));
        pe.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == "enrollments:View" &&
                c.ResourcePath == ResourceArn.ForCourse(tenantId, courseId).ResourcePath))
            .Returns(Result.Success);
        var staffResult = await behavior.Handle(new GetEnrollmentAuditQuery(Guid.NewGuid()), _ =>
            Task.FromResult<ErrorOr<EnrollmentAuditResult>>(payload), CancellationToken.None);
        staffResult.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task GetCourseView_AllowsAnonymousPublished_AndMasksDraftAndMissingAsNotFound_WithSingleRead()
    {
        var courseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        CourseViewDto View(string status) => new(courseId, "Title", null, status, Guid.NewGuid(), "Math", null,
            DateTime.UtcNow, DateTime.UtcNow, 0, 0, 0, [], [], null, tenantId);

        var cp = Substitute.For<IAuthorizationContextProvider>();
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "denied"));
        var behavior = new QueryAuthorizationBehavior<GetCourseViewQuery, CourseViewDto>(
            [new GetCourseViewQueryAuthorizer()], cp, pe);

        cp.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var calls = 0;
        var pub = await behavior.Handle(new GetCourseViewQuery(courseId, Guid.Empty), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<CourseViewDto>>(View("Published"));
        }, CancellationToken.None);
        calls.Should().Be(1);
        pub.IsError.Should().BeFalse();

        var draft = await behavior.Handle(new GetCourseViewQuery(courseId, Guid.Empty), _ =>
            Task.FromResult<ErrorOr<CourseViewDto>>(View("Draft")), CancellationToken.None);
        draft.IsError.Should().BeTrue();
        draft.FirstError.Type.Should().Be(ErrorType.NotFound);

        cp.Get(Arg.Any<CancellationToken>()).Returns(Staff(Guid.NewGuid(), tenantId));
        pe.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == "courses:View" &&
                c.ResourcePath == ResourceArn.ForCourse(tenantId, courseId).ResourcePath))
            .Returns(Result.Success);
        var staffDraft = await behavior.Handle(new GetCourseViewQuery(courseId, Guid.Empty), _ =>
            Task.FromResult<ErrorOr<CourseViewDto>>(View("Draft")), CancellationToken.None);
        staffDraft.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task GetCourseOverview_AllowsAnonymousPublished_AndMasksDraftAndMissingAsNotFound_WithSingleRead()
    {
        var courseId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        CourseOverviewDto Overview(string status) => new(Guid.NewGuid(), courseId, status, "Desc", null, null, null, "\"e1\"", tenantId);

        var cp = Substitute.For<IAuthorizationContextProvider>();
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "denied"));
        var behavior = new QueryAuthorizationBehavior<GetCourseOverviewQuery, CourseOverviewDto>(
            [new GetCourseOverviewQueryAuthorizer()], cp, pe);

        cp.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);
        var calls = 0;
        var pub = await behavior.Handle(new GetCourseOverviewQuery(courseId), _ =>
        {
            calls++;
            return Task.FromResult<ErrorOr<CourseOverviewDto>>(Overview("Published"));
        }, CancellationToken.None);
        calls.Should().Be(1);
        pub.IsError.Should().BeFalse();

        var draft = await behavior.Handle(new GetCourseOverviewQuery(courseId), _ =>
            Task.FromResult<ErrorOr<CourseOverviewDto>>(Overview("Draft")), CancellationToken.None);
        draft.IsError.Should().BeTrue();
        draft.FirstError.Type.Should().Be(ErrorType.NotFound);

        cp.Get(Arg.Any<CancellationToken>()).Returns(Staff(Guid.NewGuid(), tenantId));
        pe.Authorize(Arg.Is<AuthorizationContext>(c =>
                c.RequiredPermission == "courses.overview:Manage" &&
                c.ResourcePath == ResourceArn.ForCourse(tenantId, courseId).ResourcePath))
            .Returns(Result.Success);
        var staffDraft = await behavior.Handle(new GetCourseOverviewQuery(courseId), _ =>
            Task.FromResult<ErrorOr<CourseOverviewDto>>(Overview("Draft")), CancellationToken.None);
        staffDraft.IsError.Should().BeFalse();
    }
}
