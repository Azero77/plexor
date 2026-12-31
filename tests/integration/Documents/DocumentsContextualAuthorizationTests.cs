using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Documents.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CoursesDbContext = AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext;
using DocumentsDbContext = AlphaZero.Modules.Documents.Infrastructure.Persistance.AppDbContext;
using IdentityDbContext = AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext;

namespace Documents.Tests.Integration;

public sealed class DocumentsContextualAuthorizationTests : IClassFixture<DocumentsDeliveryApiFactory>
{
    private const string ContextHeader = "X-Context-Resource-Arn";
    private readonly DocumentsDeliveryApiFactory _factory;

    public DocumentsContextualAuthorizationTests(DocumentsDeliveryApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<Guid> SeedCourseAsync(Guid tenantId, string title)
    {
        using var scope = _factory.Services.CreateScope();
        HeaderTenantProvider.FallbackTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();

        var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
            Guid.NewGuid(), tenantId, $"Subj-{Guid.NewGuid():N}"[..16], "Desc").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, title, "Desc", subject.Id).Value;
        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return course.Id;
    }

    private async Task<Document> SeedDocumentAsync(Guid tenantId, string title, bool isPublic = false)
    {
        using var scope = _factory.Services.CreateScope();
        HeaderTenantProvider.FallbackTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<DocumentsDbContext>();

        var id = Guid.NewGuid();
        var doc = Document.Create(
            id, tenantId, title, "Desc", "pdf",
            $"documents/{tenantId}/{id}/file.pdf", 1024, null, isPublic, DateTime.UtcNow).Value;
        db.Documents.Add(doc);
        await db.SaveChangesAsync();
        return doc;
    }

    private async Task SeedDocumentAssetAsync(Guid tenantId, Guid courseId, Guid documentId, bool archived = false)
    {
        using var scope = _factory.Services.CreateScope();
        HeaderTenantProvider.FallbackTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();

        var asset = DocumentCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, documentId),
            "Worksheet", courseId, "worksheet.pdf", 1024, "application/pdf").Value;
        if (archived)
            asset.Archive();
        else
            asset.MarkAvailable();

        db.CourseAssets.Add(asset);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedPrincipalWithManagedPolicyAsync(
        Guid tenantId,
        string scopePattern,
        string managedPolicyName,
        List<InlinePolicy>? inlinePolicies = null)
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        var policy = await identityDb.ManagedPolicies
            .IgnoreQueryFilters()
            .FirstAsync(p => p.Name == managedPolicyName);

        var principalId = Guid.NewGuid();
        var dataModel = new PrincipalDataModel
        {
            Id = principalId,
            Username = $"ctx_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hashed_pw",
            Name = $"{managedPolicyName} Contextual User",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern,
            TenantId = tenantId,
            IsDeleted = false,
            InlinePolicies = inlinePolicies ?? [],
            PrincipalPolicyAssignments =
            [
                new PrincipalPolicyAssignment
                {
                    PrincipalId = principalId,
                    ManagedPolicyId = policy.Id
                }
            ]
        };

        identityDb.Principals.Add(dataModel);
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private async Task<Guid> SeedCourseScopedPrincipalAsync(
        Guid tenantId,
        Guid courseId,
        string[] allowActions,
        InlinePolicy? explicitDenyPolicy = null)
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        var policyId = Guid.NewGuid();
        var statement = ManagedPolicyStatement.Create($"Allow-{policyId:N}"[..16], allowActions.ToList(), true).Value;
        var policy = new ManagedPolicy(policyId, $"DocCtx-{policyId:N}"[..24], [statement]);
        identityDb.ManagedPolicies.Add(policy);

        var principalId = Guid.NewGuid();
        var dataModel = new PrincipalDataModel
        {
            Id = principalId,
            Username = $"ctx_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hashed_pw",
            Name = "Course Scoped Manager",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:courses/course/{courseId}/*",
            TenantId = tenantId,
            IsDeleted = false,
            InlinePolicies = explicitDenyPolicy is null ? [] : [explicitDenyPolicy],
            PrincipalPolicyAssignments =
            [
                new PrincipalPolicyAssignment
                {
                    PrincipalId = principalId,
                    ManagedPolicyId = policy.Id
                }
            ]
        };

        identityDb.Principals.Add(dataModel);
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private HttpClient CreateActorClient(Guid tenantId, Guid userId, string scopePattern, string? contextArn = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Auth-Method", nameof(AuthenticationMethod.Principal));
        client.DefaultRequestHeaders.Add("X-Principal-Scope", scopePattern);
        if (contextArn is not null)
            client.DefaultRequestHeaders.Add(ContextHeader, contextArn);
        return client;
    }

    private static object UploadPayload(string? targetResourceArn) => new
    {
        title = "Course Notes",
        description = "Notes",
        fileName = "notes.pdf",
        contentType = "application/pdf",
        fileSizeBytes = 1024L,
        isPublic = false,
        targetResourceArn
    };

    [Fact]
    public async Task CourseAManager_AllowedOnUploadGetDownloadDelete_AndDeniedOnFlatList()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var doc = await SeedDocumentAsync(tenantId, "Course A Handout");
        await SeedDocumentAssetAsync(tenantId, courseA, doc.Id);

        var scopeA = $"az:*:{tenantId}:courses/course/{courseA}/*";
        var courseAArn = ResourceArn.ForCourse(tenantId, courseA).Value;
        var managerId = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["documents:Upload", "documents:View", "documents:Delete"]);

        var client = CreateActorClient(tenantId, managerId, scopeA, courseAArn);

        (await client.GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/documents/{doc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/documents/upload", UploadPayload(courseAArn))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task CourseB_NonMember_ArchivedLink_AndWrongTenant_DeniedWith403AccessDenied()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var courseB = await SeedCourseAsync(tenantId, "Course B");
        var courseADoc = await SeedDocumentAsync(tenantId, "Doc A");
        var unlinkedDoc = await SeedDocumentAsync(tenantId, "Unlinked Doc");
        var archivedDoc = await SeedDocumentAsync(tenantId, "Archived Doc");

        await SeedDocumentAssetAsync(tenantId, courseA, courseADoc.Id);
        await SeedDocumentAssetAsync(tenantId, courseA, archivedDoc.Id, archived: true);

        var scopeA = $"az:*:{tenantId}:courses/course/{courseA}/*";
        var courseAArn = ResourceArn.ForCourse(tenantId, courseA).Value;
        var courseBArn = ResourceArn.ForCourse(tenantId, courseB).Value;
        var wrongTenantCourseArn = ResourceArn.ForCourse(otherTenantId, Guid.NewGuid()).Value;
        var managerId = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["documents:Upload", "documents:View", "documents:Delete"]);

        // Course B context (manager has no permission on Course B)
        var clientB = CreateActorClient(tenantId, managerId, scopeA, courseBArn);
        var courseBResp = await clientB.GetAsync($"/api/documents/{courseADoc.Id}");
        courseBResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await courseBResp.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Non-member document in Course A
        var clientA = CreateActorClient(tenantId, managerId, scopeA, courseAArn);
        var nonMemberResp = await clientA.GetAsync($"/api/documents/{unlinkedDoc.Id}");
        nonMemberResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await nonMemberResp.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Archived link in Course A
        var archivedResp = await clientA.GetAsync($"/api/documents/{archivedDoc.Id}");
        archivedResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await archivedResp.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Wrong-tenant context ARN
        var wrongTenantClient = CreateActorClient(tenantId, managerId, scopeA, wrongTenantCourseArn);
        var wrongResp = await wrongTenantClient.GetAsync($"/api/documents/{courseADoc.Id}");
        wrongResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrongResp.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");
    }

    [Fact]
    public async Task ExplicitDeny_IsNotBypassedByContextualFallback()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var doc = await SeedDocumentAsync(tenantId, "Denied Doc");
        await SeedDocumentAssetAsync(tenantId, courseA, doc.Id);

        var docPattern = ResourcePattern.Create(ResourceArn.ForDocument(tenantId, doc.Id).Value).Value;
        var denyStatement = PolicyStatement.Create("DenyDoc", ["documents:View", "documents:Delete"], false, [docPattern]).Value;
        var denyPolicy = new InlinePolicy(Guid.NewGuid(), "ExplicitDenyDoc", tenantId, [denyStatement]);

        var scopeA = $"az:*:{tenantId}:courses/course/{courseA}/*";
        var courseAArn = ResourceArn.ForCourse(tenantId, courseA).Value;
        var managerId = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["documents:View", "documents:Delete"], denyPolicy);

        var client = CreateActorClient(tenantId, managerId, scopeA, courseAArn);

        (await client.GetAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/documents/{doc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SharedDocument_Returns409OnDeleteForAuthorizedMember_AllowsRead_AndReturns403ForCourseB()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var courseB = await SeedCourseAsync(tenantId, "Course B");
        var sharedDoc = await SeedDocumentAsync(tenantId, "Shared PDF");

        await SeedDocumentAssetAsync(tenantId, courseA, sharedDoc.Id);
        await SeedDocumentAssetAsync(tenantId, courseB, sharedDoc.Id);

        var scopeA = $"az:*:{tenantId}:courses/course/{courseA}/*";
        var courseAArn = ResourceArn.ForCourse(tenantId, courseA).Value;
        var courseBArn = ResourceArn.ForCourse(tenantId, courseB).Value;
        var managerId = await SeedCourseScopedPrincipalAsync(
            tenantId, courseA, ["documents:View", "documents:Delete"]);

        var clientA = CreateActorClient(tenantId, managerId, scopeA, courseAArn);
        (await clientA.GetAsync($"/api/documents/{sharedDoc.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await clientA.GetAsync($"/documents/{sharedDoc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.OK);

        var deleteA = await clientA.DeleteAsync($"/api/documents/{sharedDoc.Id}");
        deleteA.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await deleteA.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        // Uniform 403 oracle guard on Course B (no permission -> must NOT leak 409)
        var clientB = CreateActorClient(tenantId, managerId, scopeA, courseBArn);
        var deleteB = await clientB.DeleteAsync($"/api/documents/{sharedDoc.Id}");
        deleteB.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await deleteB.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");
    }

    [Fact]
    public async Task TenantWideAdmin_CrossTenantTargetResourceArn_RejectedWith403()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, $"az:*:{tenantId}:*", "TenantAdminAccess");
        var doc = await SeedDocumentAsync(tenantId, "Admin Doc");
        var otherTenantCourseArn = ResourceArn.ForCourse(otherTenantId, Guid.NewGuid()).Value;

        var client = CreateActorClient(tenantId, adminId, $"az:*:{tenantId}:*");
        (await client.PostAsJsonAsync("/api/documents/upload", UploadPayload(otherTenantCourseArn)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var clientWithHeader = CreateActorClient(tenantId, adminId, $"az:*:{tenantId}:*", otherTenantCourseArn);
        (await clientWithHeader.GetAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await clientWithHeader.GetAsync($"/documents/{doc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await clientWithHeader.DeleteAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UnknownModuleContextArn_FailsClosedWith503()
    {
        var tenantId = Guid.NewGuid();
        var courseA = await SeedCourseAsync(tenantId, "Course A");
        var doc = await SeedDocumentAsync(tenantId, "Doc");
        var scopeA = $"az:*:{tenantId}:courses/course/{courseA}/*";
        var managerId = await SeedCourseScopedPrincipalAsync(tenantId, courseA, ["documents:View"]);
        var unknownModuleArn = ResourceArn.Create("thing", tenantId.ToString(), $"unknown/item/{Guid.NewGuid()}").Value.ToString();

        var client = CreateActorClient(tenantId, managerId, scopeA, unknownModuleArn);

        (await client.GetAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync($"/documents/{doc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
