using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Audits;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Courses.Presentation.Enrollments.Dashboard;
using AlphaZero.Modules.Courses.Presentation.Enrollments.Get;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using EnrollmentDto = AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment.EnrollmentDto;

namespace Courses.Tests.Integration.Security;

[Collection("Integration")]
public class RealIamEnrollmentApiFactory : ApiFactory
{
    protected override bool OwnsDatabase => false;

    public void UseSharedDatabase(ApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddScoped<IPolicyEvaluatorService, AlphaZero.Modules.Identity.Domain.Services.PolicyEvaluatorService>();
        });
    }
}

[Collection("Integration")]
public class EnrollmentAuthAndAuditTests : IClassFixture<RealIamEnrollmentApiFactory>, IDisposable
{
    private readonly RealIamEnrollmentApiFactory _factory;
    private readonly HttpClient _client;

    public EnrollmentAuthAndAuditTests(RealIamEnrollmentApiFactory factory, ApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
    }

    private void ActAs(Guid tenantId, Guid userId, string authMethod)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
    }

    private async Task<(Guid CourseId, Guid EnrollmentId)> SeedCourseAndEnrollmentAsync(
        Guid tenantId,
        Guid studentId,
        EnrollmentStatus targetStatus = EnrollmentStatus.Active,
        DateTime? accessExpiresOn = null)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
            Guid.NewGuid(), tenantId, "Math", "Math subject").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, "Calculus 101", "Intro", subject.Id).Value;
        course.AddSection("Section 1");
        var section = course.Sections.First();
        using var doc = JsonDocument.Parse("""{"type":"doc","content":[]}""");
        var articleResource = new ArticleCurriculumResource(Guid.NewGuid(), 0, doc.RootElement.Clone());
        var itemResult = course.AddItem(section.Id, "Lesson 1", ResourceType.Article, new[] { articleResource });
        itemResult.IsError.Should().BeFalse();
        course.ActivateCurriculumBit(itemResult.Value.BitIndex);

        db.Courses.Add(course);

        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, studentId, course.Id, accessExpiresOn).Value;
        if (targetStatus == EnrollmentStatus.Suspended) enrollment.Suspend("seed").IsError.Should().BeFalse();
        if (targetStatus == EnrollmentStatus.Inactive) enrollment.Deactivate().IsError.Should().BeFalse();
        db.Enrollments.Add(enrollment);

        await db.SaveChangesAsync();
        return (course.Id, enrollment.Id);
    }

    private static readonly Guid TenantSupportAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000018");
    private static readonly Guid CourseWorkerAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000014");
    private static readonly Guid TeacherAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000004");

    private async Task<Guid> SeedStaffPrincipalWithManagedPolicyAsync(
        Guid tenantId,
        Guid managedPolicyId)
    {
        var principalId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var identityScope = identityModule.CreateScope();
        var identityDb = identityScope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var managedPolicy = await identityDb.ManagedPolicies
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == managedPolicyId);

        if (managedPolicy is null)
        {
            var actions = managedPolicyId == TenantSupportAccessPolicyId
                ? new List<string> { "enrollments:List", "enrollments:View", "enrollments:Manage", "enrollments:Complete" }
                : managedPolicyId == CourseWorkerAccessPolicyId
                    ? new List<string> { "enrollments:Manage", "enrollments:Complete" }
                    : new List<string> { "enrollments:List", "enrollments:View" };
            var policyName = managedPolicyId == TenantSupportAccessPolicyId
                ? "TenantSupportAccess"
                : managedPolicyId == CourseWorkerAccessPolicyId
                    ? "CourseWorkerAccess"
                    : "TeacherAccess";
            var statement = ManagedPolicyStatement.Create("AllowManaged", actions, true).Value;
            managedPolicy = new ManagedPolicy(
                managedPolicyId,
                policyName,
                new List<ManagedPolicyStatement> { statement });
            identityDb.ManagedPolicies.Add(managedPolicy);
            await identityDb.SaveChangesAsync();
        }

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            Username = $"staff-{principalId:N}",
            PasswordHash = "hashed",
            Name = "Scoped Staff",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            TenantId = tenantId,
            IsDeleted = false,
            InlinePolicies = new List<InlinePolicy>(),
            PrincipalPolicyAssignments = new List<PrincipalPolicyAssignment>
            {
                new()
                {
                    PrincipalId = principalId,
                    ManagedPolicyId = managedPolicy.Id
                }
            }
        });

        await identityDb.SaveChangesAsync();
        return principalId;
    }

    [Fact]
    public async Task Student_Should_AccessOwnLeafRoutes_AndGet403_OnOtherStudentsAndAudit()
    {
        var tenantId = Guid.NewGuid();
        var studentA = Guid.NewGuid();
        var studentB = Guid.NewGuid();
        var (_, enrollmentA) = await SeedCourseAndEnrollmentAsync(tenantId, studentA);
        var (_, enrollmentB) = await SeedCourseAndEnrollmentAsync(tenantId, studentB);

        ActAs(tenantId, studentA, nameof(AuthenticationMethod.TenantUser));

        // Own dashboard -> 200
        var dashOwn = await _client.GetAsync($"/courses/dashboard/{studentA}");
        dashOwn.StatusCode.Should().Be(HttpStatusCode.OK);
        var dashBody = await dashOwn.Content.ReadFromJsonAsync<DashboardResponse>();
        dashBody!.Academies[tenantId].Should().ContainSingle(e => e.EnrollmentId == enrollmentA);

        // Other student's dashboard -> 403
        var dashOther = await _client.GetAsync($"/courses/dashboard/{studentB}");
        dashOther.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Own enrollments (omitted StudentId and explicit self StudentId) -> 200
        var listOwnDefault = await _client.GetAsync("/courses/enrollments");
        listOwnDefault.StatusCode.Should().Be(HttpStatusCode.OK);
        var pageOwn = await listOwnDefault.Content.ReadFromJsonAsync<PagedResult<EnrollmentDto>>();
        pageOwn!.Items.Should().ContainSingle(e => e.Id == enrollmentA);

        var listOwnExplicit = await _client.GetAsync($"/courses/enrollments?StudentId={studentA}");
        listOwnExplicit.StatusCode.Should().Be(HttpStatusCode.OK);

        // Other student's enrollments -> 403
        var listOther = await _client.GetAsync($"/courses/enrollments?StudentId={studentB}");
        listOther.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Own enrollment detail -> 200
        var getOwn = await _client.GetAsync($"/courses/enrollments/{enrollmentA}");
        getOwn.StatusCode.Should().Be(HttpStatusCode.OK);

        // Other student's enrollment detail -> 403
        var getOther = await _client.GetAsync($"/courses/enrollments/{enrollmentB}");
        getOther.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Own complete item -> 204
        var completeOwn = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentA}/complete", new { BitIndex = 0 });
        completeOwn.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Other student's complete item -> 403
        var completeOther = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentB}/complete", new { BitIndex = 0 });
        completeOther.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Audit endpoint is staff-only -> 403 for student even on own enrollment
        var auditOwn = await _client.GetAsync($"/courses/enrollments/{enrollmentA}/audit");
        auditOwn.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Staff_WithEnrollmentsManageOnly_Should_SuspendReactivateDeactivate_AndRecordRealActorAndAudit()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (_, enrollmentId) = await SeedCourseAndEnrollmentAsync(tenantId, studentId);

        // TenantSupportAccess — holds enrollments:Manage + enrollments:View, does NOT hold courses:Edit
        var supportPrincipalId = await SeedStaffPrincipalWithManagedPolicyAsync(
            tenantId,
            TenantSupportAccessPolicyId);

        ActAs(tenantId, supportPrincipalId, nameof(AuthenticationMethod.Principal));

        // Suspend
        var suspendResp = await _client.PatchAsJsonAsync($"/courses/enrollments/{enrollmentId}/suspend", new { Reason = "Billing dispute" });
        suspendResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Reactivate
        var reactivateResp = await _client.PatchAsJsonAsync($"/courses/enrollments/{enrollmentId}/reactivate", new { });
        reactivateResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Deactivate (must persist real caller actor ID, NOT null!)
        var deactivateResp = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/deactivate", new { });
        deactivateResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var detail = await _client.GetFromJsonAsync<EnrollmentResponse>($"/courses/enrollments/{enrollmentId}");
        detail!.Status.Should().Be("Inactive");
        detail.LastStatusChangedBy.Should().Be(supportPrincipalId);

        // Audit endpoint returns newest first
        var auditResp = await _client.GetAsync($"/courses/enrollments/{enrollmentId}/audit?page=1&perPage=25");
        auditResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var auditPage = await auditResp.Content.ReadFromJsonAsync<PagedResult<EnrollmentAuditEntryDto>>();
        auditPage!.TotalCount.Should().Be(3);
        auditPage.Items.Select(i => i.EventKind).Should().ContainInOrder("Deactivated", "Resumed", "Suspended");
        auditPage.Items.Should().OnlyContain(i => i.ActorId == supportPrincipalId);
        auditPage.Items.Last().Metadata["cause"].Should().Be("Billing dispute");

        // Invalid paging -> 400
        var badPaging = await _client.GetAsync($"/courses/enrollments/{enrollmentId}/audit?page=0&perPage=25");
        badPaging.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Nonexistent enrollment for authorized staff -> 404
        var missing = await _client.GetAsync($"/courses/enrollments/{Guid.NewGuid()}/audit");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // CourseWorkerAccess — holds enrollments:Manage (can suspend/reactivate/deactivate)
        var workerPrincipalId = await SeedStaffPrincipalWithManagedPolicyAsync(
            tenantId,
            CourseWorkerAccessPolicyId);
        ActAs(tenantId, workerPrincipalId, nameof(AuthenticationMethod.Principal));

        var workerReactivate = await _client.PatchAsJsonAsync($"/courses/enrollments/{enrollmentId}/reactivate", new { });
        workerReactivate.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var workerSuspend = await _client.PatchAsJsonAsync($"/courses/enrollments/{enrollmentId}/suspend", new { Reason = "Worker check" });
        workerSuspend.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var workerDeactivate = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/deactivate", new { });
        workerDeactivate.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task CheckActiveDocumentEnrollmentRequest_Should_MatchEnrolledCurriculumAndCoverImageOnly()
    {
        var tenantId = Guid.NewGuid();
        var enrolledStudent = Guid.NewGuid();
        var outsiderStudent = Guid.NewGuid();
        var expiredStudent = Guid.NewGuid();
        var docInCurriculum = Guid.NewGuid();
        var docUnassignedInPool = Guid.NewGuid();
        var docCoverImage = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
            tenantProvider.CurrentTenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
                Guid.NewGuid(), tenantId, "Physics", "Physics").Value;
            db.Subjects.Add(subject);

            var course = Course.Create(Guid.NewGuid(), tenantId, "Optics", "Optics", subject.Id).Value;
            course.AddSection("S1");
            var section = course.Sections.First();

            var attachedAsset = DocumentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, docInCurriculum),
                "Worksheet", course.Id, "worksheet.pdf", 1024, "application/pdf").Value;
            attachedAsset.MarkAvailable();

            var poolOnlyAsset = DocumentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, docUnassignedInPool),
                "Unused", course.Id, "unused.pdf", 1024, "application/pdf").Value;
            poolOnlyAsset.MarkAvailable();

            db.CourseAssets.AddRange(attachedAsset, poolOnlyAsset);

            var docResource = DocumentCurriculumResource.Create(
                Guid.NewGuid(), 0, "Worksheet", attachedAsset.Id, "pdf", isPublic: false).Value;
            var itemResult = course.AddItem(section.Id, "Doc Lesson", ResourceType.Document, new[] { docResource });
            itemResult.IsError.Should().BeFalse();
            course.ActivateCurriculumBit(itemResult.Value.BitIndex);

            var overview = CourseOverview.Create(
                Guid.NewGuid(), tenantId, course.Id,
                AlphaZero.Modules.Courses.Domain.ValueObjects.RichText.Create("""{"type":"doc","content":[]}""").Value,
                null, null, docCoverImage);

            db.Courses.Add(course);
            db.CourseOverviews.Add(overview);
            db.Enrollments.Add(Enrollment.Create(Guid.NewGuid(), tenantId, enrolledStudent, course.Id).Value);
            db.Enrollments.Add(Enrollment.Create(Guid.NewGuid(), tenantId, expiredStudent, course.Id, DateTime.UtcNow.AddMinutes(-5)).Value);
            await db.SaveChangesAsync();
        }

        var bus = _factory.Services.GetRequiredService<IBus>();
        var client = bus.CreateRequestClient<CheckActiveDocumentEnrollmentRequest>(TimeSpan.FromSeconds(10));

        // Enrolled student + attached curriculum document -> true
        var attachedResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, enrolledStudent, docInCurriculum));
        attachedResp.Message.Succeeded.Should().BeTrue();
        attachedResp.Message.HasActiveEnrollment.Should().BeTrue();

        // Enrolled student + cover image document -> true
        var coverResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, enrolledStudent, docCoverImage));
        coverResp.Message.Succeeded.Should().BeTrue();
        coverResp.Message.HasActiveEnrollment.Should().BeTrue();

        // Enrolled student + unassigned pool document -> false
        var poolResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, enrolledStudent, docUnassignedInPool));
        poolResp.Message.Succeeded.Should().BeTrue();
        poolResp.Message.HasActiveEnrollment.Should().BeFalse();

        // Outsider student + attached document -> false
        var outsiderResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, outsiderStudent, docInCurriculum));
        outsiderResp.Message.Succeeded.Should().BeTrue();
        outsiderResp.Message.HasActiveEnrollment.Should().BeFalse();

        // Expired enrollment + attached document -> false
        var expiredResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, expiredStudent, docInCurriculum));
        expiredResp.Message.Succeeded.Should().BeTrue();
        expiredResp.Message.HasActiveEnrollment.Should().BeFalse();

        // Cross-tenant -> false
        var crossTenantResp = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(Guid.NewGuid(), enrolledStudent, docInCurriculum));
        crossTenantResp.Message.Succeeded.Should().BeTrue();
        crossTenantResp.Message.HasActiveEnrollment.Should().BeFalse();
    }

    private async Task<bool> IsEnrollmentBitCompleteAsync(Guid tenantId, Guid enrollmentId, int bitIndex)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var enrollment = await db.Enrollments
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstAsync(e => e.Id == enrollmentId);
        return enrollment.Progress.IsComplete(bitIndex);
    }

    [Fact]
    public async Task CompleteItem_Should_EnforceOwnershipAndEnrollmentsCompletePolicy_WithZeroMutationOnReject()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var otherStudent = Guid.NewGuid();
        var (_, enrollmentId) = await SeedCourseAndEnrollmentAsync(tenantA, owner);

        // Non-owning student -> 403, zero mutation
        ActAs(tenantA, otherStudent, nameof(AuthenticationMethod.TenantUser));
        var otherResp = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/complete", new { BitIndex = 0 });
        otherResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await IsEnrollmentBitCompleteAsync(tenantA, enrollmentId, 0)).Should().BeFalse();

        // Unauthorized staff (TeacherAccess lacks enrollments:Complete) -> 403, zero mutation
        var teacherId = await SeedStaffPrincipalWithManagedPolicyAsync(tenantA, TeacherAccessPolicyId);
        ActAs(tenantA, teacherId, nameof(AuthenticationMethod.Principal));
        var teacherResp = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/complete", new { BitIndex = 0 });
        teacherResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await IsEnrollmentBitCompleteAsync(tenantA, enrollmentId, 0)).Should().BeFalse();

        // Cross-academy staff (TenantSupportAccess in tenant B) -> rejected, zero mutation
        var crossTenantStaffId = await SeedStaffPrincipalWithManagedPolicyAsync(tenantB, TenantSupportAccessPolicyId);
        ActAs(tenantB, crossTenantStaffId, nameof(AuthenticationMethod.Principal));
        var crossResp = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/complete", new { BitIndex = 0 });
        crossResp.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (await IsEnrollmentBitCompleteAsync(tenantA, enrollmentId, 0)).Should().BeFalse();

        // Authorized staff (TenantSupportAccess in tenant A) -> 204 and mutates DB
        var supportId = await SeedStaffPrincipalWithManagedPolicyAsync(tenantA, TenantSupportAccessPolicyId);
        ActAs(tenantA, supportId, nameof(AuthenticationMethod.Principal));
        var supportResp = await _client.PostAsJsonAsync($"/courses/enrollments/{enrollmentId}/complete", new { BitIndex = 0 });
        supportResp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await IsEnrollmentBitCompleteAsync(tenantA, enrollmentId, 0)).Should().BeTrue();
    }

    [Fact]
    public async Task UnauthorizedCaller_Should_GetIdentical403_OnRealAndMissingEnrollmentAndAudit()
    {
        var tenantId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var (_, realEnrollmentId) = await SeedCourseAndEnrollmentAsync(tenantId, owner);
        var missingEnrollmentId = Guid.NewGuid();

        ActAs(tenantId, outsider, nameof(AuthenticationMethod.TenantUser));

        var realEnrollmentResp = await _client.GetAsync($"/courses/enrollments/{realEnrollmentId}");
        var missingEnrollmentResp = await _client.GetAsync($"/courses/enrollments/{missingEnrollmentId}");
        realEnrollmentResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        missingEnrollmentResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var realAuditResp = await _client.GetAsync($"/courses/enrollments/{realEnrollmentId}/audit");
        var missingAuditResp = await _client.GetAsync($"/courses/enrollments/{missingEnrollmentId}/audit");
        realAuditResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        missingAuditResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
