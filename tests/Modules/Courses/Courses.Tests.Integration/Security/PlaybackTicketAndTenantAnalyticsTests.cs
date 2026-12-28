using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetTenantAnalytics;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.Presentation.Courses.Items;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Security;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Courses.Tests.Integration.Security;

/// <summary>
/// Real-IAM (Testing:BypassIAM=false) integration tests for T09 (MVP-09, #111):
/// - ADR-0017 D2.3 direct DB active-enrollment check on playback-ticket + route SectionId/ItemId match
/// - ADR-0016 D0.12 / ADR-0018 D3.2 GET /courses/analytics/tenant
/// </summary>
[Collection("Integration")]
public class PlaybackTicketAndTenantAnalyticsTests : IClassFixture<RealIamEnrollmentApiFactory>, IDisposable
{
    private readonly RealIamEnrollmentApiFactory _factory;
    private readonly HttpClient _client;

    public PlaybackTicketAndTenantAnalyticsTests(RealIamEnrollmentApiFactory factory, ApiFactory primaryFactory)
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
        _client.DefaultRequestHeaders.Remove("X-Access-Ticket");
    }

    private void ActAs(Guid tenantId, Guid userId, string authMethod, string? accessTicket = null)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        _client.DefaultRequestHeaders.Remove("X-Access-Ticket");
        if (accessTicket is not null)
        {
            _client.DefaultRequestHeaders.Add("X-Access-Ticket", accessTicket);
        }
    }

    private async Task<(Guid CourseId, Guid SectionId, Guid ItemId, Guid ResourceId, Guid VideoId)> SeedCourseWithVideoAsync(Guid tenantId)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, "Physics", "Physics subject").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, "Quantum 101", "Intro", subject.Id).Value;
        course.AddSection("Section 1");
        var section = course.Sections.First();

        var videoId = Guid.NewGuid();
        var videoArn = ResourceArn.ForVideo(tenantId, videoId);
        var asset = VideoCourseAsset.Create(videoId, tenantId, videoArn, "Lecture 1", course.Id).Value;
        asset.MarkAvailable();
        db.CourseAssets.Add(asset);

        var videoResource = new VideoCurriculumResource(Guid.NewGuid(), 0, asset.Id);
        var itemResult = course.AddItem(section.Id, "Lecture 1", ResourceType.Video, new[] { videoResource });
        itemResult.IsError.Should().BeFalse();
        course.ActivateCurriculumBit(itemResult.Value.BitIndex);

        db.Courses.Add(course);
        await db.SaveChangesAsync();

        var resourceId = itemResult.Value.Resources.First().Id;
        return (course.Id, section.Id, itemResult.Value.Id, resourceId, videoId);
    }

    private async Task SeedEnrollmentAsync(
        Guid tenantId,
        Guid studentId,
        Guid courseId,
        EnrollmentStatus status,
        DateTime? accessExpiresOn = null)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, studentId, courseId, accessExpiresOn).Value;
        if (status == EnrollmentStatus.Suspended) enrollment.Suspend("refund").IsError.Should().BeFalse();
        if (status == EnrollmentStatus.Expired) enrollment.MarkExpired().IsError.Should().BeFalse();
        if (status == EnrollmentStatus.Inactive) enrollment.Deactivate().IsError.Should().BeFalse();

        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync();
    }

    private async Task SeedStudentCourseViewPolicyAsync(Guid tenantId, Guid studentId, Guid courseId)
    {
        var roleId = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var identityScope = identityModule.CreateScope();
        var identityDb = identityScope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var statement = ManagedPolicyStatement.Create(
            "AllowCourseView",
            new List<string> { "courses:View" },
            true).Value;
        var managedPolicy = new ManagedPolicy(
            policyId,
            $"StudentCourseView-{policyId:N}",
            new List<ManagedPolicyStatement> { statement });
        identityDb.ManagedPolicies.Add(managedPolicy);

        var principal = Principal.Create(
            roleId,
            $"plan-role-{roleId:N}",
            "system-role",
            "PlanRole",
            PrincipalType.Role,
            null,
            tenantId,
            false).Value;
        principal.AddPolicy(managedPolicy);

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = roleId,
            Username = principal.Username,
            PasswordHash = "system-role",
            Name = principal.Name,
            PrincipalType = PrincipalType.Role,
            TenantId = tenantId,
            IsDeleted = false,
            InlinePolicies = new List<InlinePolicy>(),
            PrincipalPolicyAssignments = new List<PrincipalPolicyAssignment>
            {
                new()
                {
                    PrincipalId = roleId,
                    ManagedPolicyId = policyId
                }
            }
        });

        var tenantUser = TenantUser.Hydrate(studentId, tenantId, $"ext-{studentId:N}", "Test Student", null, null);
        identityDb.TenantUsers.Add(tenantUser);

        var assignment = TenantUserPrincipalAssignment.Create(
            tenantId,
            tenantUser,
            principal,
            ResourceArn.ForCourse(tenantId, courseId).ToString(),
            DateTime.UtcNow).Value;

        identityDb.TenantPrincipalAssignments.Add(assignment);

        await identityDb.SaveChangesAsync();
    }

    private async Task<Guid> SeedStaffWithActionsAsync(Guid tenantId, params string[] actions)
    {
        var principalId = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var identityScope = identityModule.CreateScope();
        var identityDb = identityScope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var statement = ManagedPolicyStatement.Create(
            "AllowStaff",
            actions.ToList(),
            true).Value;
        var managedPolicy = new ManagedPolicy(
            policyId,
            $"StaffPolicy-{policyId:N}",
            new List<ManagedPolicyStatement> { statement });
        identityDb.ManagedPolicies.Add(managedPolicy);

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            Username = $"staff-{principalId:N}",
            PasswordHash = "hashed",
            Name = "StaffPrincipal",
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
                    ManagedPolicyId = policyId
                }
            }
        });

        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private string MintUnexpiredAccessTicket(Guid tenantId, Guid studentId)
    {
        using var scope = _factory.Services.CreateScope();
        var signer = scope.ServiceProvider.GetRequiredService<IAccessTicketSigner>();
        return signer.GenerateTicket(
            tenantId,
            studentId,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow.AddHours(2),
            TimeSpan.FromHours(2));
    }

    [Fact]
    public async Task PlaybackTicket_ActiveEnrolledStudent_ShouldSucceed_WithoutAccessTicket()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, videoId) = await SeedCourseWithVideoAsync(tenantId);
        await SeedEnrollmentAsync(tenantId, studentId, courseId, EnrollmentStatus.Active, DateTime.UtcNow.AddDays(30));
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);

        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser));

        var response = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"body: {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<IssuePlaybackTicketResponse>();
        body!.VideoId.Should().Be(videoId);
        body.Ticket.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(EnrollmentStatus.Suspended)]
    [InlineData(EnrollmentStatus.Expired)]
    [InlineData(EnrollmentStatus.Inactive)]
    public async Task PlaybackTicket_NonActiveStudent_ShouldBeRejected409_EvenWithUnexpiredAccessTicket(EnrollmentStatus status)
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, _) = await SeedCourseWithVideoAsync(tenantId);
        await SeedEnrollmentAsync(tenantId, studentId, courseId, status);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);
        var ticket = MintUnexpiredAccessTicket(tenantId, studentId);

        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser), ticket);

        var response = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"status {status}, body: {await response.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task PlaybackTicket_ElapsedAccessWindow_ShouldBeRejected409_EvenWithUnexpiredAccessTicket()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, _) = await SeedCourseWithVideoAsync(tenantId);
        await SeedEnrollmentAsync(tenantId, studentId, courseId, EnrollmentStatus.Active, DateTime.UtcNow.AddMinutes(-1));
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);
        var ticket = MintUnexpiredAccessTicket(tenantId, studentId);

        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser), ticket);

        var response = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"body: {await response.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task PlaybackTicket_UnEnrolledStudent_ShouldBeRejected403_EvenWithUnexpiredAccessTicket()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, _) = await SeedCourseWithVideoAsync(tenantId);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);
        var ticket = MintUnexpiredAccessTicket(tenantId, studentId);

        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser), ticket);

        var response = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"body: {await response.Content.ReadAsStringAsync()}");
    }

    [Theory]
    [InlineData("courses:Edit")]
    [InlineData("courses:Approve")]
    public async Task PlaybackTicket_StaffWithEditOrApprove_ShouldSucceedWithoutEnrollment(string extraPermission)
    {
        var tenantId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, videoId) = await SeedCourseWithVideoAsync(tenantId);
        var staffId = await SeedStaffWithActionsAsync(tenantId, "courses:View", extraPermission);

        ActAs(tenantId, staffId, nameof(AuthenticationMethod.Principal));

        var response = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"body: {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<IssuePlaybackTicketResponse>();
        body!.VideoId.Should().Be(videoId);
    }

    [Fact]
    public async Task PlaybackTicket_MismatchedSectionOrItemId_ShouldReturn404()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, _) = await SeedCourseWithVideoAsync(tenantId);
        await SeedEnrollmentAsync(tenantId, studentId, courseId, EnrollmentStatus.Active);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);

        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser));

        var wrongSection = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{Guid.NewGuid()}/items/{itemId}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });
        wrongSection.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var wrongItem = await _client.PostAsJsonAsync(
            $"/courses/{courseId}/sections/{sectionId}/items/{Guid.NewGuid()}/playback-ticket",
            new IssuePlaybackTicketRequest { CourseId = courseId, ResourceId = resourceId });
        wrongItem.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TenantAnalytics_ShouldReturnAccurateAcademyScopedCounts_AndRejectUnauthorizedRoles()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
            tenantProvider.CurrentTenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var subject = Subject.Create(Guid.NewGuid(), tenantId, "CS", "CS").Value;
            db.Subjects.Add(subject);

            using var doc = System.Text.Json.JsonDocument.Parse("""{"type":"doc","content":[]}""");
            // Draft course
            var draft = Course.Create(Guid.NewGuid(), tenantId, "Draft", "d", subject.Id).Value;
            // UnderReview course
            var underReview = Course.Create(Guid.NewGuid(), tenantId, "Review", "r", subject.Id).Value;
            underReview.AddSection("S1");
            underReview.AddItem(underReview.Sections.First().Id, "L1", ResourceType.Article, new[] { new ArticleCurriculumResource(Guid.NewGuid(), 0, doc.RootElement.Clone()) });
            underReview.SubmitForReview().IsError.Should().BeFalse();
            // Published course (direct publish via domain service)
            var published = Course.Create(Guid.NewGuid(), tenantId, "Published", "p", subject.Id).Value;
            published.AddSection("S1");
            published.AddItem(published.Sections.First().Id, "L1", ResourceType.Article, new[] { new ArticleCurriculumResource(Guid.NewGuid(), 0, doc.RootElement.Clone()) });
            published.AddPlan("Standard", Guid.NewGuid());
            var overview = CourseOverview.Create(
                Guid.NewGuid(),
                tenantId,
                published.Id,
                AlphaZero.Modules.Courses.Domain.ValueObjects.RichText.Create("""{"type":"doc","content":[]}""").Value,
                null,
                null,
                Guid.NewGuid());
            new AlphaZero.Modules.Courses.Domain.Services.CoursePublishingService(
                    new AlphaZero.Modules.Courses.Domain.Services.CourseReadinessService())
                .Publish(published, overview, canDirectPublish: true)
                .IsError.Should().BeFalse();

            db.Courses.AddRange(draft, underReview, published);

            var active = Enrollment.Create(Guid.NewGuid(), tenantId, Guid.NewGuid(), published.Id).Value;
            var suspended = Enrollment.Create(Guid.NewGuid(), tenantId, Guid.NewGuid(), published.Id).Value;
            suspended.Suspend("test");
            var expired = Enrollment.Create(Guid.NewGuid(), tenantId, Guid.NewGuid(), published.Id).Value;
            expired.MarkExpired();
            var inactive = Enrollment.Create(Guid.NewGuid(), tenantId, Guid.NewGuid(), published.Id).Value;
            inactive.Deactivate();

            db.Enrollments.AddRange(active, suspended, expired, inactive);
            await db.SaveChangesAsync();

            // Other tenant data that must NOT leak into tenantId's counts
            tenantProvider.CurrentTenantId = otherTenantId;
            var otherSubject = Subject.Create(Guid.NewGuid(), otherTenantId, "Other", "o").Value;
            var otherCourse = Course.Create(Guid.NewGuid(), otherTenantId, "OtherCourse", "o", otherSubject.Id).Value;
            var otherEnrollment = Enrollment.Create(Guid.NewGuid(), otherTenantId, Guid.NewGuid(), otherCourse.Id).Value;
            db.Subjects.Add(otherSubject);
            db.Courses.Add(otherCourse);
            db.Enrollments.Add(otherEnrollment);
            await db.SaveChangesAsync();
        }

        // TenantAdmin / TenantCourseManager (holds courses:ViewAnalytics) -> 200
        var adminId = await SeedStaffWithActionsAsync(tenantId, "courses:ViewAnalytics");
        ActAs(tenantId, adminId, nameof(AuthenticationMethod.Principal));

        var okResp = await _client.GetAsync("/courses/analytics/tenant");
        okResp.StatusCode.Should().Be(HttpStatusCode.OK, $"body: {await okResp.Content.ReadAsStringAsync()}");
        var dto = await okResp.Content.ReadFromJsonAsync<TenantAnalyticsDto>();
        dto.Should().NotBeNull();
        dto!.TenantId.Should().Be(tenantId);
        dto.TotalCourses.Should().Be(3);
        dto.PublishedCourses.Should().Be(1);
        dto.DraftCourses.Should().Be(1);
        dto.UnderReviewCourses.Should().Be(1);
        dto.TotalEnrollments.Should().Be(4);
        dto.ActiveEnrollments.Should().Be(1);
        dto.SuspendedEnrollments.Should().Be(1);
        dto.ExpiredEnrollments.Should().Be(1);
        dto.InactiveEnrollments.Should().Be(1);

        // Unauthorized staff (no courses:ViewAnalytics) -> 403
        var workerId = await SeedStaffWithActionsAsync(tenantId, "courses:View", "courses:Edit");
        ActAs(tenantId, workerId, nameof(AuthenticationMethod.Principal));
        var workerResp = await _client.GetAsync("/courses/analytics/tenant");
        workerResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Student -> 403
        var studentId = Guid.NewGuid();
        ActAs(tenantId, studentId, nameof(AuthenticationMethod.TenantUser));
        var studentResp = await _client.GetAsync("/courses/analytics/tenant");
        studentResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
