using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.Tests.Integration.Abstractions;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Assessments.Tests.Integration;

[Collection("AssessmentsApi")]
public sealed class AssessmentsContextualAuthorizationTests(AssessmentsApiFactory factory) : IAsyncLifetime
{
    private const string ContextHeader = "X-Context-Resource-Arn";

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();

    private Guid _courseA;
    private Guid _courseB;
    private Guid _managerA;
    private Guid _admin;

    private string CourseAArn => ResourceArn.ForCourse(_tenantId, _courseA).ToString();
    private string CourseBArn => ResourceArn.ForCourse(_tenantId, _courseB).ToString();
    private string OtherTenantCourseArn => ResourceArn.ForCourse(_otherTenantId, Guid.NewGuid()).ToString();

    public async Task InitializeAsync()
    {
        using var scope = factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
        var assessmentsDb = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext>();
        var coursesDb = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext>();

        await identityDb.Database.MigrateAsync();
        await assessmentsDb.Database.MigrateAsync();
        await coursesDb.Database.MigrateAsync();
        await IdentitySeedReader.SeedAsync(identityDb, includeDevUsers: true);

        _courseA = await SeedCourseAsync(_tenantId, "Course A");
        _courseB = await SeedCourseAsync(_tenantId, "Course B");

        _managerA = await SeedPrincipalAsync(
            _tenantId,
            $"az:*:{_tenantId:D}:courses/course/{_courseA}/*",
            [
                "assessments:Create",
                "assessments:View",
                "assessments:Edit",
                "assessments:Publish",
                "assessments:Archive",
                "assessments:ViewSubmissions"
            ]);

        _admin = await SeedPrincipalAsync(
            _tenantId,
            $"az:*:{_tenantId:D}:*",
            [
                "assessments:Create",
                "assessments:View",
                "assessments:Edit",
                "assessments:Publish",
                "assessments:Archive",
                "assessments:ViewSubmissions"
            ]);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Guid> SeedCourseAsync(Guid tenantId, string title)
    {
        using var scope = factory.Services.CreateScope();
        var ambient = scope.ServiceProvider.GetRequiredService<IAmbientTenantContext>();
        using var _ = ambient.Push(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, $"Subj-{Guid.NewGuid():N}", "desc").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, title, "desc", subject.Id).Value;
        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return course.Id;
    }

    private async Task<Guid> SeedAssessmentAsync(Guid tenantId, string title = "Quiz", bool withContent = true)
    {
        using var scope = factory.Services.CreateScope();
        var ambient = scope.ServiceProvider.GetRequiredService<IAmbientTenantContext>();
        using var _ = ambient.Push(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext>();

        var id = Guid.NewGuid();
        var assessment = Assessment.Create(
            id,
            tenantId,
            title,
            "desc",
            AlphaZero.Modules.Assessments.Domain.Enums.AssessmentType.MCQ,
            5m).Value;

        if (withContent)
        {
            var validator = new AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies.McqAssessmentValidator();
            assessment.UpdateContent(McqContent("q1"), validator);
        }

        db.Assessments.Add(assessment);
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SeedCourseAssessmentAssetAsync(Guid tenantId, Guid courseId, Guid assessmentId, bool archived = false)
    {
        using var scope = factory.Services.CreateScope();
        var ambient = scope.ServiceProvider.GetRequiredService<IAmbientTenantContext>();
        using var _ = ambient.Push(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext>();

        var asset = AssessmentCourseAsset.Create(
            Guid.NewGuid(),
            tenantId,
            ResourceArn.ForAssessment(tenantId, assessmentId),
            "Quiz",
            courseId).Value;

        if (archived)
            asset.Archive();
        else
            asset.MarkAvailable();

        db.CourseAssets.Add(asset);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedPrincipalAsync(
        Guid tenantId,
        string scopePattern,
        string[] allowActions,
        PolicyStatement[]? inlineStatements = null)
    {
        var principalId = Guid.NewGuid();
        var policyId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var statement = ManagedPolicyStatement.Create("AllowAuthoring", allowActions.ToList(), true).Value;
        var policy = new ManagedPolicy(policyId, $"CtxAssess-{policyId:N}", [statement]);
        identityDb.ManagedPolicies.Add(policy);

        var inlinePolicies = new List<InlinePolicy>();
        if (inlineStatements is { Length: > 0 })
            inlinePolicies.Add(new InlinePolicy(Guid.NewGuid(), "DenyInline", tenantId, inlineStatements));

        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            TenantId = tenantId,
            Username = $"ca-{principalId:N}"[..16],
            PasswordHash = "hash",
            Name = "Contextual Test Principal",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern,
            IsDeleted = false,
            InlinePolicies = inlinePolicies,
            PrincipalPolicyAssignments = [new() { PrincipalId = principalId, ManagedPolicyId = policyId }]
        });

        await identityDb.SaveChangesAsync();
        return principalId;
    }

    private HttpClient CreateClient(Guid userId, string? contextArn = null)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", _tenantId.ToString());
        if (contextArn is not null)
            client.DefaultRequestHeaders.Add(ContextHeader, contextArn);
        return client;
    }

    private static AssessmentContent McqContent(string questionId) =>
        new()
        {
            Version = "1.0",
            Items =
            [
                new AssessmentItem
                {
                    Id = questionId,
                    Type = AlphaZero.Modules.Assessments.Domain.Enums.ItemType.Question,
                    QuestionType = AlphaZero.Modules.Assessments.Domain.Enums.QuestionType.MCQ,
                    Points = 10m,
                    RenderData = new { text = "2+2?" },
                    GradingData = new GradingData
                    {
                        Choices =
                        [
                            new Choice { Id = "a", RenderData = new { text = "3" } },
                            new Choice { Id = "b", RenderData = new { text = "4" } }
                        ],
                        CorrectChoiceId = "b"
                    }
                }
            ]
        };

    [Fact]
    public async Task CourseAManager_CanCreateAndLifecycleManage_WithinCourseA_AndFlatListsStayDenied()
    {
        var assessmentId = await SeedAssessmentAsync(_tenantId, "Course A Quiz", withContent: true);
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseA, assessmentId);

        var client = CreateClient(_managerA, CourseAArn);

        // Create with valid Course A targetResourceArn succeeds
        var createResp = await client.PostAsJsonAsync("/assessments", new
        {
            title = "Created In Course A",
            type = "MCQ",
            passingScore = 5,
            initialContent = McqContent("q1"),
            targetResourceArn = CourseAArn
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        // Single-assessment lifecycle succeeds with Course A context
        (await client.GetAsync($"/assessments/{assessmentId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/assessments/submissions?assessmentId={assessmentId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/assessments/{assessmentId}", new { title = "Updated", passingScore = 6 })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PutAsJsonAsync($"/assessments/{assessmentId}/content", new { content = McqContent("q2") })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PatchAsync($"/assessments/{assessmentId}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PatchAsync($"/assessments/{assessmentId}/archive", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Flat list endpoints remain tenant-wide only even with valid Course A context header
        (await client.GetAsync("/assessments")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/assessments/submissions")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task WrongCourse_NonMember_Archived_AndWrongTenant_AreDeniedWith403()
    {
        var memberInCourseBOnly = await SeedAssessmentAsync(_tenantId, "Course B Only");
        var archivedInCourseA = await SeedAssessmentAsync(_tenantId, "Archived Link");
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseB, memberInCourseBOnly);
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseA, archivedInCourseA, archived: true);

        var managerAWithCourseA = CreateClient(_managerA, CourseAArn);
        var managerAWithCourseB = CreateClient(_managerA, CourseBArn);
        var managerAWithWrongTenant = CreateClient(_managerA, OtherTenantCourseArn);

        // Wrong course context
        var wrongCourse = await managerAWithCourseB.GetAsync($"/assessments/{memberInCourseBOnly}");
        wrongCourse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrongCourse.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Non-member in Course A
        var nonMember = await managerAWithCourseA.GetAsync($"/assessments/{memberInCourseBOnly}");
        nonMember.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await nonMember.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Archived CourseAsset link in Course A
        var archived = await managerAWithCourseA.GetAsync($"/assessments/{archivedInCourseA}");
        archived.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await archived.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Wrong-tenant context header
        var wrongTenant = await managerAWithWrongTenant.GetAsync($"/assessments/{memberInCourseBOnly}");
        wrongTenant.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrongTenant.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");
    }

    [Fact]
    public async Task ExplicitDenyOnFlatResource_IsNotBypassedByContextualHint()
    {
        var assessmentId = await SeedAssessmentAsync(_tenantId, "Explicitly Denied Quiz");
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseA, assessmentId);

        var deniedFlatArn = ResourceArn.ForAssessment(_tenantId, assessmentId).ToString();
        var denyStatement = PolicyStatement.Create(
            "DenyFlatView",
            ["assessments:View"],
            false,
            [ResourcePattern.Create(deniedFlatArn).Value]).Value;

        var principalWithDeny = await SeedPrincipalAsync(
            _tenantId,
            $"az:*:{_tenantId:D}:courses/course/{_courseA}/*",
            ["assessments:View"],
            [denyStatement]);

        var client = CreateClient(principalWithDeny, CourseAArn);
        var resp = await client.GetAsync($"/assessments/{assessmentId}");
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await resp.Content.ReadAsStringAsync()).Should().Contain("Access.ExplicitDeny");
    }

    [Fact]
    public async Task SharedAssessment_AllowsReads_Returns409OnMutateAfterPermissionAndMembershipPass()
    {
        var sharedId = await SeedAssessmentAsync(_tenantId, "Shared Quiz", withContent: true);
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseA, sharedId);
        await SeedCourseAssessmentAssetAsync(_tenantId, _courseB, sharedId);

        var client = CreateClient(_managerA, CourseAArn);

        // Reads on shared assessments are allowed
        (await client.GetAsync($"/assessments/{sharedId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/assessments/submissions?assessmentId={sharedId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Mutating operations return 409 Resource.SharedAcrossContainers
        var update = await client.PutAsJsonAsync($"/assessments/{sharedId}", new { title = "Nope", passingScore = 5 });
        update.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await update.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        var updateContent = await client.PutAsJsonAsync($"/assessments/{sharedId}/content", new { content = McqContent("q2") });
        updateContent.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await updateContent.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        var publish = await client.PatchAsync($"/assessments/{sharedId}/publish", null);
        publish.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await publish.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");

        var archive = await client.PatchAsync($"/assessments/{sharedId}/archive", null);
        archive.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await archive.Content.ReadAsStringAsync()).Should().Contain("Resource.SharedAcrossContainers");
    }

    [Fact]
    public async Task TenantWideAdmin_IsRejected_OnCrossTenantTargetResourceArn_AndUnknownModuleFailsClosed503()
    {
        var adminClient = CreateClient(_admin);

        // Cross-tenant targetResourceArn rejected even for tenant-wide admin
        var crossTenantCreate = await adminClient.PostAsJsonAsync("/assessments", new
        {
            title = "Cross Tenant",
            type = "MCQ",
            passingScore = 5,
            targetResourceArn = OtherTenantCourseArn
        });
        crossTenantCreate.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await crossTenantCreate.Content.ReadAsStringAsync()).Should().Contain("Access.Denied");

        // Unknown module key fails closed with 503
        var assessmentId = await SeedAssessmentAsync(_tenantId, "Unknown Module Quiz");
        var unknownModuleArn = ResourceArn.Create("thing", _tenantId.ToString("D"), $"unknown/item/{Guid.NewGuid():D}").Value.ToString();
        var managerUnknown = CreateClient(_managerA, unknownModuleArn);

        var unavailable = await managerUnknown.GetAsync($"/assessments/{assessmentId}");
        unavailable.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
