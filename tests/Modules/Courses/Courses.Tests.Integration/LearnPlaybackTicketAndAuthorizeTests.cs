using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Courses.Presentation.Courses.Items;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Modules.VideoUploading.Domain.Models;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Security;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using Courses.Tests.Integration.Security;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using VideoAppDbContext = AlphaZero.Modules.VideoUploading.Infrastructure.Persistance.AppDbContext;
using Xunit;

namespace Courses.Tests.Integration;

/// <summary>
/// Real-IAM (Testing:BypassIAM=false) integration tests for ticket #163 (T5, ADR-0020):
/// - AuthorizeCourseResourceRequest over the MassTransit in-memory module bus
/// - POST /learn/courses/{courseId}/resources/{resourceId}/playback-ticket -> VideoUploading acceptance & mismatch rejection
/// - POST /learn/courses/{courseId}/resources/{resourceId}/preview/playback-ticket (AllowAnonymous)
/// </summary>
[Collection("Integration")]
public class LearnPlaybackTicketAndAuthorizeTests : IClassFixture<RealIamEnrollmentApiFactory>, IDisposable
{
    private readonly RealIamEnrollmentApiFactory _factory;
    private readonly HttpClient _client;

    public LearnPlaybackTicketAndAuthorizeTests(RealIamEnrollmentApiFactory factory, ApiFactory primaryFactory)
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
        _client.DefaultRequestHeaders.Remove("X-Device-Id");
        _client.DefaultRequestHeaders.Remove("X-Test-Anonymous");
    }

    private void ActAs(Guid tenantId, Guid? userId, string? authMethod = null, string? deviceId = null)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Remove("X-Test-Anonymous");
        if (userId.HasValue)
            _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.Value.ToString());
        else
            _client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        if (!string.IsNullOrWhiteSpace(authMethod))
            _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        _client.DefaultRequestHeaders.Remove("X-Device-Id");
        if (!string.IsNullOrWhiteSpace(deviceId))
            _client.DefaultRequestHeaders.Add("X-Device-Id", deviceId);
    }

    private async Task<(Guid CourseId, Guid SectionId, Guid ItemId, Guid ResourceId, Guid CourseAssetId, Guid ExternalVideoId)> SeedCourseWithVideoAsync(
        Guid tenantId,
        bool publish = true,
        bool isPreview = false)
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

        var externalVideoId = Guid.NewGuid();
        var videoArn = ResourceArn.ForVideo(tenantId, externalVideoId);
        var asset = VideoCourseAsset.Create(Guid.NewGuid(), tenantId, videoArn, "Lecture 1", course.Id).Value;
        asset.MarkAvailable();
        db.CourseAssets.Add(asset);

        var videoResource = new VideoCurriculumResource(Guid.NewGuid(), 0, asset.Id, isPreview: isPreview);
        var itemResult = course.AddItem(section.Id, "Lecture 1", ResourceType.Video, [videoResource]);
        itemResult.IsError.Should().BeFalse();
        course.ActivateCurriculumBit(itemResult.Value.BitIndex);

        if (publish)
        {
            course.AddPlan("Standard", Guid.NewGuid()).IsError.Should().BeFalse();
            course.SubmitForReview().IsError.Should().BeFalse();
            course.Approve().IsError.Should().BeFalse();
            course.Publish().IsError.Should().BeFalse();
        }

        db.Courses.Add(course);
        await db.SaveChangesAsync();

        var resourceId = itemResult.Value.Resources.First().Id;
        return (course.Id, section.Id, itemResult.Value.Id, resourceId, asset.Id, externalVideoId);
    }

    private async Task<(Guid CourseId, Guid ResourceId)> SeedPublishedCourseWithPreviewDocumentAsync(Guid tenantId)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, "Docs", "Docs subject").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, "Docs Course", "Intro", subject.Id).Value;
        course.AddSection("Section 1");
        var section = course.Sections.First();

        var docId = Guid.NewGuid();
        var asset = DocumentCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, docId), "Handout", course.Id,
            "handout.pdf", 1024, "application/pdf").Value;
        asset.MarkAvailable();
        db.CourseAssets.Add(asset);

        var docResource = new DocumentCurriculumResource(Guid.NewGuid(), 0, "Handout", asset.Id, isPreview: true);
        var itemResult = course.AddItem(section.Id, "Handout", ResourceType.Document, [docResource]);
        itemResult.IsError.Should().BeFalse();
        course.ActivateCurriculumBit(itemResult.Value.BitIndex);
        course.AddPlan("Standard", Guid.NewGuid()).IsError.Should().BeFalse();
        course.SubmitForReview().IsError.Should().BeFalse();
        course.Approve().IsError.Should().BeFalse();
        course.Publish().IsError.Should().BeFalse();

        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return (course.Id, itemResult.Value.Resources.First().Id);
    }

    private async Task SeedPublishedVideoAsync(Guid tenantId, Guid videoId)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var videoDb = scope.ServiceProvider.GetRequiredService<VideoAppDbContext>();

        var video = Video.Create(
            videoId, tenantId, "Lecture 1", null,
            new VideoMetadata("lesson.mp4", "video/mp4", 1024, "h264"),
            DateTime.UtcNow).Value;
        video!.UpdateSpecifications(new VideoSpecifications(TimeSpan.FromSeconds(60), new Resolution(1920, 1080)));
        video.MarkAsPublished(DateTime.UtcNow);
        videoDb.Videos.Add(video);
        await videoDb.SaveChangesAsync();
    }

    private async Task SeedActiveEnrollmentAsync(Guid tenantId, Guid studentId, Guid courseId)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, studentId, courseId).Value;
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

        var statement = ManagedPolicyStatement.Create("AllowCourseView", ["courses:View"], true).Value;
        var managedPolicy = new ManagedPolicy(policyId, $"StudentCourseView-{policyId:N}", [statement]);
        identityDb.ManagedPolicies.Add(managedPolicy);

        var principal = Principal.Create(
            roleId, $"plan-role-{roleId:N}", "system-role", "PlanRole",
            PrincipalType.Role, null, tenantId, false).Value;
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
            InlinePolicies = [],
            PrincipalPolicyAssignments = [new() { PrincipalId = roleId, ManagedPolicyId = policyId }]
        });

        var tenantUser = TenantUser.Hydrate(studentId, tenantId, $"ext-{studentId:N}", "Test Student", null, null);
        identityDb.TenantUsers.Add(tenantUser);

        var assignment = TenantUserPrincipalAssignment.Create(
            tenantId, tenantUser, principal,
            ResourceArn.ForCourse(tenantId, courseId).ToString(), DateTime.UtcNow).Value;
        identityDb.TenantPrincipalAssignments.Add(assignment);
        await identityDb.SaveChangesAsync();
    }

    [Fact]
    public async Task AuthorizeCourseResource_ShouldAllowEnrolledAuthorizedStudent_AndFailClosedOtherwise()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, sectionId, itemId, resourceId, assetId, externalVideoId) =
            await SeedCourseWithVideoAsync(tenantId, publish: true, isPreview: false);
        await SeedActiveEnrollmentAsync(tenantId, studentId, courseId);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);

        // Deliberately clear ambient tenant to prove consumer uses explicit TenantId.
        TestTenantProvider.StaticTenantId = Guid.Empty;
        using var scope = _factory.Services.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<IRequestClient<AuthorizeCourseResourceRequest>>();

        var allowed = await client.GetResponse<AuthorizeCourseResourceResponse>(
            new AuthorizeCourseResourceRequest(tenantId, studentId, "TenantUser", courseId, resourceId, "Video"));
        allowed.Message.Allowed.Should().BeTrue();
        allowed.Message.ErrorCode.Should().BeNull();
        allowed.Message.CourseAssetId.Should().Be(assetId);
        allowed.Message.ExternalResourceId.Should().Be(externalVideoId);
        allowed.Message.CanonicalResourceArn.Should().Be(ResourceArn.ForVideo(tenantId, externalVideoId).ToString());
        allowed.Message.SectionId.Should().Be(sectionId);
        allowed.Message.CurriculumItemId.Should().Be(itemId);

        var wrongType = await client.GetResponse<AuthorizeCourseResourceResponse>(
            new AuthorizeCourseResourceRequest(tenantId, studentId, "TenantUser", courseId, resourceId, "Document"));
        wrongType.Message.Allowed.Should().BeFalse();
        wrongType.Message.CourseAssetId.Should().BeNull();
        wrongType.Message.ExternalResourceId.Should().BeNull();
        wrongType.Message.SectionId.Should().BeNull();
        wrongType.Message.CurriculumItemId.Should().BeNull();

        var wrongTenant = await client.GetResponse<AuthorizeCourseResourceResponse>(
            new AuthorizeCourseResourceRequest(Guid.NewGuid(), studentId, "TenantUser", courseId, resourceId, "Video"));
        wrongTenant.Message.Allowed.Should().BeFalse();
        wrongTenant.Message.CourseAssetId.Should().BeNull();

        var unenrolled = await client.GetResponse<AuthorizeCourseResourceResponse>(
            new AuthorizeCourseResourceRequest(tenantId, Guid.NewGuid(), "TenantUser", courseId, resourceId, "Video"));
        unenrolled.Message.Allowed.Should().BeFalse();
        unenrolled.Message.ErrorCode.Should().Be("Enrollment.Required");
        unenrolled.Message.ExternalResourceId.Should().BeNull();
    }

    [Fact]
    public async Task LearnPlaybackTicket_ShouldIssueTicket_AcceptedByVideoUploading_AndRejectFingerprintMismatch()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (courseId, _, _, resourceId, _, externalVideoId) =
            await SeedCourseWithVideoAsync(tenantId, publish: true, isPreview: false);
        await SeedPublishedVideoAsync(tenantId, externalVideoId);
        await SeedActiveEnrollmentAsync(tenantId, studentId, courseId);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);

        ActAs(tenantId, studentId, "TenantUser", deviceId: "dev-1");
        var ticketResp = await _client.PostAsync(
            $"/learn/courses/{courseId}/resources/{resourceId}/playback-ticket", content: null);

        ticketResp.StatusCode.Should().Be(HttpStatusCode.OK, await ticketResp.Content.ReadAsStringAsync());
        ticketResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var body = (await ticketResp.Content.ReadFromJsonAsync<IssuePlaybackTicketResponse>())!;
        body.VideoId.Should().Be(externalVideoId);
        body.ExpiresInSeconds.Should().Be(120);

        // Matching device succeeds in VideoUploading.
        var sessionResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = body.Ticket });
        sessionResp.StatusCode.Should().Be(HttpStatusCode.OK, await sessionResp.Content.ReadAsStringAsync());

        // Mismatched device is rejected by VideoUploading.
        ActAs(tenantId, studentId, "TenantUser", deviceId: "dev-2");
        var mismatchResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = body.Ticket });
        mismatchResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await mismatchResp.Content.ReadAsStringAsync()).Should().Contain("Ticket.FingerprintMismatch");
    }

    [Fact]
    public async Task PreviewPlaybackTicket_ShouldAllowPublishedPreviewVideo_AndRejectInvalidCases()
    {
        var tenantId = Guid.NewGuid();
        var (pubCourseId, _, _, previewResId, _, externalVideoId) =
            await SeedCourseWithVideoAsync(tenantId, publish: true, isPreview: true);
        var (nonPrevCourseId, _, _, nonPrevResId, _, _) =
            await SeedCourseWithVideoAsync(tenantId, publish: true, isPreview: false);
        var (draftCourseId, _, _, draftResId, _, _) =
            await SeedCourseWithVideoAsync(tenantId, publish: false, isPreview: true);
        var (docCourseId, docResId) =
            await SeedPublishedCourseWithPreviewDocumentAsync(tenantId);

        // Anonymous caller (no X-Test-User-Id, no auth method)
        ActAs(tenantId, userId: null);

        var okResp = await _client.PostAsync(
            $"/learn/courses/{pubCourseId}/resources/{previewResId}/preview/playback-ticket", content: null);
        okResp.StatusCode.Should().Be(HttpStatusCode.OK, await okResp.Content.ReadAsStringAsync());
        okResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var ticketBody = (await okResp.Content.ReadFromJsonAsync<IssuePlaybackTicketResponse>())!;
        ticketBody.VideoId.Should().Be(externalVideoId);
        ticketBody.ExpiresInSeconds.Should().Be(120);

        using (var scope = _factory.Services.CreateScope())
        {
            var signer = scope.ServiceProvider.GetRequiredService<IPlaybackTicketSigner>();
            signer.TryVerifyTicket(ticketBody.Ticket, out var payload, out var err).Should().BeTrue(err);
            payload!.UserId.Should().Be(Guid.Empty);
            payload.TenantId.Should().Be(tenantId);
            payload.VideoId.Should().Be(externalVideoId);
        }

        var nonPrevResp = await _client.PostAsync(
            $"/learn/courses/{nonPrevCourseId}/resources/{nonPrevResId}/preview/playback-ticket", content: null);
        nonPrevResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var draftResp = await _client.PostAsync(
            $"/learn/courses/{draftCourseId}/resources/{draftResId}/preview/playback-ticket", content: null);
        draftResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var docResp = await _client.PostAsync(
            $"/learn/courses/{docCourseId}/resources/{docResId}/preview/playback-ticket", content: null);
        docResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnonymousPlaybackSession_ShouldAcceptValidPreviewTicket_AndRejectInvalidCases()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var (pubCourseId, _, _, previewResId, _, externalVideoId) =
            await SeedCourseWithVideoAsync(tenantId, publish: true, isPreview: true);
        await SeedPublishedVideoAsync(tenantId, externalVideoId);

        // Mint valid preview ticket anonymously with device fingerprint.
        ActAs(tenantId, userId: null, deviceId: "anon-dev-1");
        var ticketResp = await _client.PostAsync(
            $"/learn/courses/{pubCourseId}/resources/{previewResId}/preview/playback-ticket", content: null);
        ticketResp.StatusCode.Should().Be(HttpStatusCode.OK, await ticketResp.Content.ReadAsStringAsync());
        var previewTicket = (await ticketResp.Content.ReadFromJsonAsync<IssuePlaybackTicketResponse>())!.Ticket;

        // 1. Valid preview ticket + matching tid/vid/fp -> 200 OK
        var okResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = previewTicket });
        okResp.StatusCode.Should().Be(HttpStatusCode.OK, await okResp.Content.ReadAsStringAsync());

        // 2. Wrong fingerprint -> 403
        ActAs(tenantId, userId: null, deviceId: "anon-dev-2");
        var badFpResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = previewTicket });
        badFpResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Wrong tenant -> 403
        ActAs(Guid.NewGuid(), userId: null, deviceId: "anon-dev-1");
        var badTidResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = previewTicket });
        badTidResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 4. Wrong videoId -> 403
        ActAs(tenantId, userId: null, deviceId: "anon-dev-1");
        var badVidResp = await _client.PostAsJsonAsync(
            $"/api/videos/{Guid.NewGuid()}/playback-session", new { Ticket = previewTicket });
        badVidResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 5. Expired preview ticket -> 403
        string expiredTicket;
        string userBoundTicket;
        using (var scope = _factory.Services.CreateScope())
        {
            var signer = scope.ServiceProvider.GetRequiredService<IPlaybackTicketSigner>();
            expiredTicket = signer.GenerateTicket(tenantId, Guid.Empty, externalVideoId, TimeSpan.FromSeconds(-10), "anon-dev-1");
            userBoundTicket = signer.GenerateTicket(tenantId, studentId, externalVideoId, TimeSpan.FromSeconds(120), "anon-dev-1");
        }
        var expiredResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = expiredTicket });
        expiredResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 6. User-bound ticket redeemed anonymously -> 403 Ticket.UserMismatch
        var userBoundResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { Ticket = userBoundTicket });
        userBoundResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await userBoundResp.Content.ReadAsStringAsync()).Should().Contain("Ticket.UserMismatch");

        // 7. No ticket anonymously -> 401
        var noTicketResp = await _client.PostAsJsonAsync(
            $"/api/videos/{externalVideoId}/playback-session", new { });
        noTicketResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
