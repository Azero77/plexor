using System.Net;
using System.Net.Http.Json;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AlphaZero.Modules.Courses.Presentation.Courses.Create;
using AlphaZero.Modules.Courses.Presentation.Courses.Plans.AddPlan;
using AlphaZero.Modules.Courses.Presentation.Courses.Plans.UpdatePlan;
using AlphaZero.Modules.Courses.Presentation.Enrollments.Enroll;
using AlphaZero.Modules.Courses.Presentation.Subjects.Create;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Modules.Identity.Presentation.Principals.Commands.CreatePrincipal;

namespace Courses.Tests.Integration;

/// <summary>
/// ADR 0002 / 0005 / 0007 / 0008: Plans reference an independent pre-created Identity principal;
/// Identity generates and owns the principal GUID and policies, Courses keeps PrincipalId immutable
/// and unique across all plan rows, and Enrollment records CoursePlanId while granting the plan's
/// PrincipalId for both windowed and unlimited plans.
/// </summary>
public class EnrollmentGrantTests : BaseIntegrationTest
{
    public EnrollmentGrantTests(ApiFactory factory) : base(factory)
    {
    }

    private async Task<T> ExecuteIdentityDbAsync<T>(Func<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext, Task<T>> action)
    {
        var identityModule = Factory.Services.GetRequiredService<IdentityModule>();
        using var scope = identityModule.CreateScope();
        var db = scope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
        return await action(db);
    }

    private async Task ExecuteIdentityDbAsync(Func<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext, Task> action)
    {
        var identityModule = Factory.Services.GetRequiredService<IdentityModule>();
        using var scope = identityModule.CreateScope();
        var db = scope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
        await action(db);
    }

    private async Task<Guid> CreateCourse(Guid tenantId)
    {
        SetTenant(tenantId);

        var subResp = await Client.PostAsJsonAsync("/courses/subjects", new CreateSubjectRequest { Name = "CS" });
        var subjectId = (await subResp.Content.ReadFromJsonAsync<CreateSubjectResponse>())!.Id;

        var courseResp = await Client.PostAsJsonAsync("/courses", new CreateCourseRequest { Title = "Grant Course", SubjectId = subjectId });
        var courseId = (await courseResp.Content.ReadFromJsonAsync<CreateCourseResponse>())!.Id;

        return courseId;
    }

    private async Task SeedIdentityStudentAsync(Guid tenantId, Guid userId, string username)
    {
        await ExecuteIdentityDbAsync(async db =>
        {
            if (!await db.TenantUsers.AnyAsync(u => u.Id == userId))
            {
                db.TenantUsers.Add(TenantUser.Hydrate(userId, tenantId, $"sub-{username}", username, mainDeviceId: null, lastMainDeviceSwitchDate: null));
                await db.SaveChangesAsync();
            }
        });
    }

    private async Task<Guid> CreatePrincipalViaApiAsync(string username, string name)
    {
        Client.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");
        var resp = await Client.PostAsJsonAsync("/identity/principals", new CreatePrincipalRequest
        {
            Username = username,
            Password = "StrongPassword123!",
            PrincipalType = "Role",
            Name = name
        });
        Client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<CreatePrincipalResponse>())!.Id;
    }

    [Fact]
    public async Task WindowedPlan_Should_ReferencePreCreatedPrincipal_And_GrantItOnEnrollWithCoursePlanId()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await CreateCourse(tenantId);

        SetTenant(tenantId);
        var principalId = await CreatePrincipalViaApiAsync($"windowed-{Guid.NewGuid():N}", "Windowed Plan Role");

        var addPlanResp = await Client.PostAsJsonAsync($"/courses/{courseId}/plans",
            new AddPlanRequest { CourseId = courseId, Name = "Limited", PrincipalId = principalId, AccessWindowDays = 14 });
        var addBody = await addPlanResp.Content.ReadAsStringAsync();
        addPlanResp.StatusCode.Should().Be(HttpStatusCode.OK, because: addBody);
        var planId = (await addPlanResp.Content.ReadFromJsonAsync<AddPlanResponse>())!.PlanId;

        var studentId = Guid.NewGuid();
        await SeedIdentityStudentAsync(tenantId, studentId, "Grantee");

        SetTenant(tenantId);
        var enrollResp = await Client.PostAsJsonAsync("/courses/enroll",
            new EnrollInCourseRequest { StudentId = studentId, CourseId = courseId });
        enrollResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var enrollmentId = (await enrollResp.Content.ReadFromJsonAsync<EnrollInCourseResponse>())!.EnrollmentId;

        var enrollment = await DbContext.Enrollments.FindAsync(enrollmentId);
        enrollment!.CoursePlanId.Should().Be(planId);
        enrollment.AccessExpiresOn.Should().NotBeNull();
        (enrollment.AccessExpiresOn!.Value - enrollment.EnrolledOn).TotalDays.Should().BeInRange(13.9, 14.1);

        var expectedArn = $"az:course:{tenantId}:courses/course/{courseId}";
        var grantRows = await WaitForAsync(async () =>
        {
            var rows = await ExecuteIdentityDbAsync(db =>
                db.TenantPrincipalAssignments
                    .Where(a => a.TenantUser.Id == studentId && a.TenantId == tenantId)
                    .ToListAsync());
            return rows.Count > 0 ? rows : null;
        });

        grantRows.Should().NotBeNull();
        grantRows!.Should().ContainSingle(a => a.PrincipalId == principalId && a.Resource.Value == expectedArn);
    }

    [Fact]
    public async Task UnlimitedPlan_Should_GrantPlanPrincipal_And_RecordCoursePlanId()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await CreateCourse(tenantId);

        SetTenant(tenantId);
        var planPrincipalId = await CreatePrincipalViaApiAsync($"unlimited-{Guid.NewGuid():N}", "Unlimited Plan Role");

        var addPlanResp = await Client.PostAsJsonAsync($"/courses/{courseId}/plans",
            new AddPlanRequest { CourseId = courseId, Name = "Unlimited", PrincipalId = planPrincipalId });
        addPlanResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var planId = (await addPlanResp.Content.ReadFromJsonAsync<AddPlanResponse>())!.PlanId;

        var studentId = Guid.NewGuid();
        await SeedIdentityStudentAsync(tenantId, studentId, "UnlimitedGrantee");

        SetTenant(tenantId);
        var enrollResp = await Client.PostAsJsonAsync("/courses/enroll",
            new EnrollInCourseRequest { StudentId = studentId, CourseId = courseId });
        enrollResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var enrollmentId = (await enrollResp.Content.ReadFromJsonAsync<EnrollInCourseResponse>())!.EnrollmentId;

        var enrollment = await DbContext.Enrollments.FindAsync(enrollmentId);
        enrollment!.CoursePlanId.Should().Be(planId);
        enrollment.AccessExpiresOn.Should().BeNull();

        var expectedArn = $"az:course:{tenantId}:courses/course/{courseId}";
        var grantRows = await WaitForAsync(async () =>
        {
            var rows = await ExecuteIdentityDbAsync(db =>
                db.TenantPrincipalAssignments
                    .Where(a => a.TenantUser.Id == studentId && a.TenantId == tenantId)
                    .ToListAsync());
            return rows.Count > 0 ? rows : null;
        });

        grantRows.Should().NotBeNull();
        grantRows!.Should().ContainSingle(a => a.PrincipalId == planPrincipalId && a.Resource.Value == expectedArn);
    }

    [Fact]
    public async Task AddPlan_Should_RejectSoftDeletedOrMissingPrincipal_And_KeepPrincipalImmutableOnUpdate()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await CreateCourse(tenantId);

        SetTenant(tenantId);
        var deletedPrincipalId = await CreatePrincipalViaApiAsync($"deleted-{Guid.NewGuid():N}", "Deleted Role");
        var delResp = await Client.DeleteAsync($"/identity/principals/{deletedPrincipalId}");
        delResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deletedPlanResp = await Client.PostAsJsonAsync($"/courses/{courseId}/plans",
            new AddPlanRequest { CourseId = courseId, Name = "Retired", PrincipalId = deletedPrincipalId });
        deletedPlanResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var missingPlanResp = await Client.PostAsJsonAsync($"/courses/{courseId}/plans",
            new AddPlanRequest { CourseId = courseId, Name = "Missing", PrincipalId = Guid.NewGuid() });
        missingPlanResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var activePrincipalId = await CreatePrincipalViaApiAsync($"active-{Guid.NewGuid():N}", "Active Role");
        var okPlanResp = await Client.PostAsJsonAsync($"/courses/{courseId}/plans",
            new AddPlanRequest { CourseId = courseId, Name = "Standard", PrincipalId = activePrincipalId });
        okPlanResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var planId = (await okPlanResp.Content.ReadFromJsonAsync<AddPlanResponse>())!.PlanId;

        var updateResp = await Client.PutAsJsonAsync($"/courses/{courseId}/plans/{planId}",
            new UpdatePlanRequest { CourseId = courseId, PlanId = planId, Name = "Standard Renamed", AccessWindowDays = 7 });
        updateResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var plan = await DbContext.CoursePlans.FirstAsync(p => p.Id == planId);
        plan.PrincipalId.Should().Be(activePrincipalId);
        plan.AccessWindowDays.Should().Be(7);
    }

    private async Task<T?> WaitForAsync<T>(Func<Task<T?>> probe, int maxAttempts = 60) where T : class
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            var result = await probe();
            if (result is not null) return result;
            await Task.Delay(100);
        }

        return default;
    }
}
