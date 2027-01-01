using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using Courses.Tests.Integration.Security;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Courses.Tests.Integration;

/// <summary>
/// Real-IAM integration tests for ticket #172 (T4, ADR-0022):
/// - IContextualAuthorizationRouter -> queue:auth-courses
/// - Unknown moduleKey fails closed with 503
/// - Archived membership denied with uniform Access.Denied
/// - Uniform Access.Denied oracle guard before shared-asset probe
/// - Mutating shared asset returns Resource.SharedAcrossContainers after permission + membership pass
/// </summary>
[Collection("Integration")]
public class ContextualAuthorizationIntegrationTests : IClassFixture<RealIamEnrollmentApiFactory>
{
    private readonly RealIamEnrollmentApiFactory _factory;

    public ContextualAuthorizationIntegrationTests(RealIamEnrollmentApiFactory factory, ApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
    }

    private async Task<Guid> SeedCourseAsync(Guid tenantId, string title)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, $"Subj-{Guid.NewGuid():N}", "desc").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, title, "desc", subject.Id).Value;
        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return course.Id;
    }

    private async Task SeedVideoAssetAsync(Guid tenantId, Guid courseId, Guid videoId, bool archived = false)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var asset = VideoCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForVideo(tenantId, videoId), "Lecture", courseId).Value;
        if (archived)
            asset.Archive();
        else
            asset.MarkAvailable();

        db.CourseAssets.Add(asset);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedCourseScopedPrincipalAsync(Guid tenantId, Guid courseId, params string[] actions)
    {
        var principalId = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var identityScope = identityModule.CreateScope();
        var identityDb = identityScope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var statement = ManagedPolicyStatement.Create("CourseAuthoring", actions.ToList(), true).Value;
        var policy = new ManagedPolicy(policyId, $"CourseAuthor-{policyId:N}", [statement]);
        identityDb.ManagedPolicies.Add(policy);

        var scopePattern = ResourcePattern.Create($"az:*:{tenantId}:courses/course/{courseId}/*").Value;
        var principal = Principal.Create(
            principalId, $"author-{principalId:N}", "hash", "Author",
            PrincipalType.User, scopePattern.Value, tenantId, false).Value;
        principal.AddPolicy(policy);

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            TenantId = tenantId,
            Username = principal.Username,
            PasswordHash = "hash",
            Name = principal.Name,
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern.Value,
            IsDeleted = false,
            InlinePolicies = [],
            PrincipalPolicyAssignments = [new() { PrincipalId = principalId, ManagedPolicyId = policyId }]
        });
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    [Fact]
    public async Task Router_ShouldFailClosedWith503_WhenQueueDoesNotExist()
    {
        var tenantId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<IContextualAuthorizationRouter>();

        var unknownArn = ResourceArn.Create("thing", tenantId.ToString(), $"unknown/item/{Guid.NewGuid()}").Value.ToString();
        var result = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(tenantId, Guid.NewGuid(), "Principal", unknownArn, null, "video:View"),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
    }

    [Fact]
    public async Task Router_ShouldDenyArchivedMembership_AndEnforceOracleGuardAndSharedAssetConflict()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var courseB = await SeedCourseAsync(tenantId, "Course B");
        var sharedVideoId = Guid.NewGuid();
        var archivedVideoId = Guid.NewGuid();

        await SeedVideoAssetAsync(tenantId, courseA, sharedVideoId);
        await SeedVideoAssetAsync(tenantId, courseB, sharedVideoId);
        await SeedVideoAssetAsync(tenantId, courseA, archivedVideoId, archived: true);

        var authorA = await SeedCourseScopedPrincipalAsync(tenantId, courseA, "video:Edit", "video:View");
        var outsider = await SeedCourseScopedPrincipalAsync(tenantId, courseB, "video:View");

        using var scope = _factory.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<IContextualAuthorizationRouter>();

        var courseAArn = ResourceArn.ForCourse(tenantId, courseA).ToString();
        var sharedVideoArn = ResourceArn.ForVideo(tenantId, sharedVideoId).ToString();
        var archivedVideoArn = ResourceArn.ForVideo(tenantId, archivedVideoId).ToString();

        // 1. Oracle guard: caller without video:Edit on courseA gets uniform Access.Denied (not Resource.SharedAcrossContainers)
        var deniedNoPerm = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(tenantId, outsider, "Principal", courseAArn, sharedVideoArn, "video:Edit", IsMutating: true));
        deniedNoPerm.IsError.Should().BeFalse();
        deniedNoPerm.Value.Allowed.Should().BeFalse();
        deniedNoPerm.Value.ErrorCode.Should().Be("Access.Denied");
        deniedNoPerm.Value.IsSharedAcrossContainers.Should().BeFalse();

        // 2. Archived membership denied with uniform Access.Denied
        var deniedArchived = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(tenantId, authorA, "Principal", courseAArn, archivedVideoArn, "video:View", IsMutating: false));
        deniedArchived.IsError.Should().BeFalse();
        deniedArchived.Value.Allowed.Should().BeFalse();
        deniedArchived.Value.ErrorCode.Should().Be("Access.Denied");

        // 3. Mutating shared asset after permission + membership pass returns Resource.SharedAcrossContainers
        var conflictShared = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(tenantId, authorA, "Principal", courseAArn, sharedVideoArn, "video:Edit", IsMutating: true));
        conflictShared.IsError.Should().BeFalse();
        conflictShared.Value.Allowed.Should().BeFalse();
        conflictShared.Value.ErrorCode.Should().Be("Resource.SharedAcrossContainers");
        conflictShared.Value.IsSharedAcrossContainers.Should().BeTrue();
    }

    [Fact]
    public async Task Router_ShouldDeny_WhenCourseIsSoftDeletedEvenIfAssetIsActive()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await SeedCourseAsync(tenantId, "Soft-deleted Course");
        var videoId = Guid.NewGuid();
        await SeedVideoAssetAsync(tenantId, courseId, videoId, archived: false);
        var author = await SeedCourseScopedPrincipalAsync(tenantId, courseId, "video:View");

        using (var deleteScope = _factory.Services.CreateScope())
        {
            var tenantProvider = deleteScope.ServiceProvider.GetRequiredService<TestTenantProvider>();
            tenantProvider.CurrentTenantId = tenantId;
            var db = deleteScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var course = await db.Courses.FindAsync(courseId);
            db.Courses.Remove(course!);
            await db.SaveChangesAsync();
        }

        using var scope = _factory.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<IContextualAuthorizationRouter>();
        var result = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(
                tenantId,
                author,
                "Principal",
                ResourceArn.ForCourse(tenantId, courseId).ToString(),
                ResourceArn.ForVideo(tenantId, videoId).ToString(),
                "video:View",
                IsMutating: false));

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeFalse();
        result.Value.ErrorCode.Should().Be("Access.Denied");
    }

    [Fact]
    public async Task Router_ShouldAllowMutating_WhenOtherSharingCourseIsSoftDeleted()
    {
        var tenantId = Guid.NewGuid();
        var activeCourseId = await SeedCourseAsync(tenantId, "Active Course");
        var deletedCourseId = await SeedCourseAsync(tenantId, "Soft-deleted Sharing Course");
        var videoId = Guid.NewGuid();

        await SeedVideoAssetAsync(tenantId, activeCourseId, videoId, archived: false);
        await SeedVideoAssetAsync(tenantId, deletedCourseId, videoId, archived: false);
        var author = await SeedCourseScopedPrincipalAsync(tenantId, activeCourseId, "video:Edit");

        using (var deleteScope = _factory.Services.CreateScope())
        {
            var tenantProvider = deleteScope.ServiceProvider.GetRequiredService<TestTenantProvider>();
            tenantProvider.CurrentTenantId = tenantId;
            var db = deleteScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var course = await db.Courses.FindAsync(deletedCourseId);
            db.Courses.Remove(course!);
            await db.SaveChangesAsync();
        }

        using var scope = _factory.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<IContextualAuthorizationRouter>();
        var result = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(
                tenantId,
                author,
                "Principal",
                ResourceArn.ForCourse(tenantId, activeCourseId).ToString(),
                ResourceArn.ForVideo(tenantId, videoId).ToString(),
                "video:Edit",
                IsMutating: true));

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeTrue();
        result.Value.IsSharedAcrossContainers.Should().BeFalse();
    }
}
