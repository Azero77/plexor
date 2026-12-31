using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.VideoUploading.Domain.Models;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CoursesDbContext = AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext;
using IdentityDbContext = AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext;
using VideoDbContext = AlphaZero.Modules.VideoUploading.Infrastructure.Persistance.AppDbContext;

namespace VideoUploading.Tests.Integration.Security;

/// <summary>
/// Real-IAM integration tests for ticket #173 (T6a, ADR-0022):
/// Contextual authorization on VideoUploading endpoints with Testing:BypassIAM=false.
/// </summary>
public sealed class VideoContextualAuthorizationIntegrationTests : IClassFixture<VideoSecurityApiFactory>
{
    private readonly VideoSecurityApiFactory _factory;

    public VideoContextualAuthorizationIntegrationTests(VideoSecurityApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<Guid> SeedCourseAsync(Guid tenantId, string title)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, $"Subj-{Guid.NewGuid():N}", "desc").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, title, "desc", subject.Id).Value;
        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return course.Id;
    }

    private async Task<Guid> SeedVideoAsync(Guid tenantId)
    {
        using var scope = _factory.Services.CreateScope();
        var videoDb = scope.ServiceProvider.GetRequiredService<VideoDbContext>();

        var videoId = Guid.NewGuid();
        var metadata = new AlphaZero.Modules.VideoUploading.Domain.Models.VideoMetadata(
            originalFileName: "ctx.mp4",
            contentType: "video/mp4",
            fileSize: 2048,
            transcodingMethod: "FFMPEG",
            encryptionMethod: "None");

        var video = Video.Create(videoId, tenantId, "Contextual Video", "Desc", metadata, DateTime.UtcNow).Value;
        videoDb.Videos.Add(video);
        await videoDb.SaveChangesAsync();
        return videoId;
    }

    private async Task SeedVideoAssetAsync(Guid tenantId, Guid courseId, Guid videoId, bool archived = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();

        var asset = VideoCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForVideo(tenantId, videoId), "Lecture", courseId).Value;
        if (archived)
            asset.Archive();
        else
            asset.MarkAvailable();

        db.CourseAssets.Add(asset);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedCourseScopedPrincipalAsync(
        Guid tenantId,
        Guid courseId,
        string[] allowActions,
        string[]? denyActions = null)
    {
        var principalId = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var scopePattern = ResourcePattern.Create($"az:*:{tenantId}:courses/course/{courseId}/*").Value;

        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        var statements = new List<ManagedPolicyStatement>
        {
            ManagedPolicyStatement.Create("CourseAllow", allowActions.ToList(), true).Value
        };
        if (denyActions is { Length: > 0 })
            statements.Add(ManagedPolicyStatement.Create("CourseDeny", denyActions.ToList(), false).Value);

        identityDb.ManagedPolicies.Add(new ManagedPolicy(policyId, $"VideoCtx-{policyId:N}", statements));
        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            TenantId = tenantId,
            Username = $"vctx_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hash",
            Name = "Course Scoped Manager",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern.Value,
            IsDeleted = false,
            InlinePolicies = [],
            PrincipalPolicyAssignments = [new() { PrincipalId = principalId, ManagedPolicyId = policyId }]
        });
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private async Task<Guid> SeedTenantWidePrincipalWithExplicitDenyAsync(Guid tenantId, string managedPolicyName, params string[] denyActions)
    {
        var principalId = Guid.NewGuid();
        var denyPolicyId = Guid.NewGuid();

        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        var allowPolicy = await identityDb.ManagedPolicies
            .IgnoreQueryFilters()
            .FirstAsync(p => p.Name == managedPolicyName);

        identityDb.ManagedPolicies.Add(new ManagedPolicy(
            denyPolicyId,
            $"ExplicitDeny-{denyPolicyId:N}",
            [ManagedPolicyStatement.Create("ExplicitDeny", denyActions.ToList(), false).Value]));

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            TenantId = tenantId,
            Username = $"vdeny_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hash",
            Name = "Explicit Deny User",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            IsDeleted = false,
            InlinePolicies = [],
            PrincipalPolicyAssignments =
            [
                new() { PrincipalId = principalId, ManagedPolicyId = allowPolicy.Id },
                new() { PrincipalId = principalId, ManagedPolicyId = denyPolicyId }
            ]
        });
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private async Task<Guid> SeedTenantWidePrincipalAsync(Guid tenantId, string managedPolicyName)
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var policy = await identityDb.ManagedPolicies
            .IgnoreQueryFilters()
            .FirstAsync(p => p.Name == managedPolicyName);

        var principalId = Guid.NewGuid();
        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            TenantId = tenantId,
            Username = $"vadm_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hash",
            Name = $"{managedPolicyName} User",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            IsDeleted = false,
            PrincipalPolicyAssignments = [new() { PrincipalId = principalId, ManagedPolicyId = policy.Id }]
        });
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private HttpClient CreateClientFor(Guid tenantId, Guid principalId, string scopePattern, string? contextArn = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-User-Id", principalId.ToString());
        client.DefaultRequestHeaders.Add("X-Auth-Method", nameof(AuthenticationMethod.Principal));
        client.DefaultRequestHeaders.Add("X-Principal-Scope", scopePattern);
        if (!string.IsNullOrWhiteSpace(contextArn))
            client.DefaultRequestHeaders.Add("X-Context-Resource-Arn", contextArn);
        return client;
    }

    [Fact]
    public async Task CourseAManager_CanGetStateEditDeleteAndStreamCourseAVideo_ButNotFlatList()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var videoA = await SeedVideoAsync(tenantId);
        await SeedVideoAssetAsync(tenantId, courseA, videoA);

        var managerA = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["video:View", "video:Edit", "video:Delete", "video:Stream"]);
        var client = CreateClientFor(
            tenantId, managerA, $"az:*:{tenantId}:courses/course/{courseA}/*", ResourceArn.ForCourse(tenantId, courseA).ToString());

        // Flat collection LIST stays tenant-wide only
        (await client.GetAsync("/api/video-uploading/debug/videos")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Single-video contextual read, state, stream, edit, delete succeed
        (await client.GetAsync($"/api/video-uploading/debug/videos/{videoA}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var stateStatus = (await client.GetAsync($"/api/video-uploading/debug/videos/{videoA}/state")).StatusCode;
        stateStatus.Should().NotBe(HttpStatusCode.Forbidden);
        stateStatus.Should().NotBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync($"/api/video/{videoA}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PatchAsJsonAsync($"/api/video-uploading/debug/videos/{videoA}", new { Title = "Updated", Description = "Desc" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/video-uploading/debug/videos/{videoA}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task CourseB_NonMember_WrongTenant_AndArchivedLink_Return403()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantA, "Course A");
        var courseB = await SeedCourseAsync(tenantA, "Course B");
        var courseOtherTenant = await SeedCourseAsync(tenantB, "Other Tenant Course");

        var videoInA = await SeedVideoAsync(tenantA);
        var archivedVideo = await SeedVideoAsync(tenantA);
        await SeedVideoAssetAsync(tenantA, courseA, videoInA);
        await SeedVideoAssetAsync(tenantA, courseA, archivedVideo, archived: true);

        var managerA = await SeedCourseScopedPrincipalAsync(tenantA, courseA, ["video:View", "video:Stream"]);
        var managerB = await SeedCourseScopedPrincipalAsync(tenantA, courseB, ["video:View", "video:Stream"]);

        // Course B manager referencing Course A context -> 403
        var clientBOnA = CreateClientFor(
            tenantA, managerB, $"az:*:{tenantA}:courses/course/{courseB}/*", ResourceArn.ForCourse(tenantA, courseA).ToString());
        (await clientBOnA.GetAsync($"/api/video-uploading/debug/videos/{videoInA}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Non-member (Course B manager referencing Course B context for video in A) -> 403
        var clientBOnB = CreateClientFor(
            tenantA, managerB, $"az:*:{tenantA}:courses/course/{courseB}/*", ResourceArn.ForCourse(tenantA, courseB).ToString());
        (await clientBOnB.GetAsync($"/api/video-uploading/debug/videos/{videoInA}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Wrong-tenant context ARN -> 403
        var clientWrongTenant = CreateClientFor(
            tenantA, managerA, $"az:*:{tenantA}:courses/course/{courseA}/*", ResourceArn.ForCourse(tenantB, courseOtherTenant).ToString());
        (await clientWrongTenant.GetAsync($"/api/video-uploading/debug/videos/{videoInA}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Archived link -> 403
        var clientA = CreateClientFor(
            tenantA, managerA, $"az:*:{tenantA}:courses/course/{courseA}/*", ResourceArn.ForCourse(tenantA, courseA).ToString());
        (await clientA.GetAsync($"/api/video-uploading/debug/videos/{archivedVideo}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await clientA.GetAsync($"/api/video/{archivedVideo}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ExplicitDeny_IsNotBypassed_ByValidContextHint()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var videoA = await SeedVideoAsync(tenantId);
        await SeedVideoAssetAsync(tenantId, courseA, videoA);

        var deniedActor = await SeedTenantWidePrincipalWithExplicitDenyAsync(tenantId, "TenantCourseManagerAccess", "video:View", "video:Stream");
        var client = CreateClientFor(
            tenantId, deniedActor, $"az:*:{tenantId}:*", ResourceArn.ForCourse(tenantId, courseA).ToString());

        var getResp = await client.GetAsync($"/api/video-uploading/debug/videos/{videoA}");
        getResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await getResp.Content.ReadAsStringAsync()).Should().Contain("Access.ExplicitDeny");

        var streamResp = await client.GetAsync($"/api/video/{videoA}");
        streamResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await streamResp.Content.ReadAsStringAsync()).Should().Contain("Access.ExplicitDeny");
    }

    [Fact]
    public async Task SharedVideo_AllowsReadAndStream_Returns409OnMutate_And403OracleGuard()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var courseB = await SeedCourseAsync(tenantId, "Course B");
        var sharedVideo = await SeedVideoAsync(tenantId);

        await SeedVideoAssetAsync(tenantId, courseA, sharedVideo);
        await SeedVideoAssetAsync(tenantId, courseB, sharedVideo);

        var managerA = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["video:View", "video:Stream", "video:Edit", "video:Delete"]);
        var readOnlyA = await SeedCourseScopedPrincipalAsync(tenantId, courseA, ["video:View"]);

        var clientA = CreateClientFor(
            tenantId, managerA, $"az:*:{tenantId}:courses/course/{courseA}/*", ResourceArn.ForCourse(tenantId, courseA).ToString());
        var clientReadOnly = CreateClientFor(
            tenantId, readOnlyA, $"az:*:{tenantId}:courses/course/{courseA}/*", ResourceArn.ForCourse(tenantId, courseA).ToString());

        // Read & stream allowed on shared video
        (await clientA.GetAsync($"/api/video-uploading/debug/videos/{sharedVideo}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await clientA.GetAsync($"/api/video/{sharedVideo}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Mutating shared video returns 409 Resource.SharedAcrossContainers after permission + membership pass
        var patchResp = await clientA.PatchAsJsonAsync(
            $"/api/video-uploading/debug/videos/{sharedVideo}", new { Title = "Nope", Description = "Desc" });
        patchResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await patchResp.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        var deleteResp = await clientA.DeleteAsync($"/api/video-uploading/debug/videos/{sharedVideo}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await deleteResp.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        // Oracle guard: caller without edit permission gets uniform 403 Access.Denied (not 409)
        var deniedEdit = await clientReadOnly.PatchAsJsonAsync(
            $"/api/video-uploading/debug/videos/{sharedVideo}", new { Title = "Nope", Description = "Desc" });
        deniedEdit.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await deniedEdit.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");
    }

    [Fact]
    public async Task Upload_WithCrossTenantTargetResourceArn_RejectedForTenantWideAdmin()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var courseInB = await SeedCourseAsync(tenantB, "Course In B");
        var adminA = await SeedTenantWidePrincipalAsync(tenantA, "TenantCourseManagerAccess");

        var client = CreateClientFor(tenantA, adminA, $"az:*:{tenantA}:*");
        var resp = await client.PostAsJsonAsync("/api/video-uploading/upload", new
        {
            fileName = "spoof.mp4",
            contentType = "video/mp4",
            title = "Cross-tenant upload",
            targetResourceArn = ResourceArn.ForCourse(tenantB, courseInB).ToString()
        });

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UnknownContextModuleKey_FailsClosedWith503()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var videoA = await SeedVideoAsync(tenantId);
        var managerA = await SeedCourseScopedPrincipalAsync(tenantId, courseA, ["video:View"]);

        var unknownArn = ResourceArn.Create("thing", tenantId.ToString(), $"unknown/item/{Guid.NewGuid()}").Value.ToString();
        var client = CreateClientFor(
            tenantId, managerA, $"az:*:{tenantId}:courses/course/{courseA}/*", unknownArn);

        var resp = await client.GetAsync($"/api/video-uploading/debug/videos/{videoA}");
        resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
