using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.GetAssessment;
using AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.Tests.Integration.Abstractions;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Assessments.Tests.Integration;

[Collection("AssessmentsApi")]
public sealed class AssessmentsStaffLifecycleTests : IAsyncLifetime
{
    private readonly AssessmentsApiFactory _factory;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _courseWorkerId = Guid.NewGuid();
    private readonly Guid _teacherId = Guid.NewGuid();
    private readonly Guid _courseManagerId = Guid.NewGuid();
    private readonly Guid _studentId = Guid.NewGuid();

    private static readonly Guid StudentAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid TeacherAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid TenantCourseManagerPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000013");
    private static readonly Guid CourseWorkerPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000014");

    public AssessmentsStaffLifecycleTests(AssessmentsApiFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var assessmentsDb = scope.ServiceProvider
            .GetRequiredService<AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext>();

        await identityDb.Database.MigrateAsync();
        await assessmentsDb.Database.MigrateAsync();
        await IdentitySeedReader.SeedAsync(identityDb, includeDevUsers: true);

        var scopePattern = $"az:*:{_tenantId:D}:*";

        await EnsurePrincipalWithPolicyAsync(identityDb, _courseWorkerId, $"cw-{_courseWorkerId:N}"[..16], "Course Worker", scopePattern, CourseWorkerPolicyId);
        await EnsurePrincipalWithPolicyAsync(identityDb, _teacherId, $"tc-{_teacherId:N}"[..16], "Teacher", scopePattern, TeacherAccessPolicyId);
        await EnsurePrincipalWithPolicyAsync(identityDb, _courseManagerId, $"cm-{_courseManagerId:N}"[..16], "Course Manager", scopePattern, TenantCourseManagerPolicyId);

        // Ensure TenantUser student with StudentAccess role assignment
        var existingUser = await identityDb.TenantUsers.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == _studentId);
        if (existingUser is null)
        {
            var studentRolePrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var tenantUser = TenantUser.Hydrate(_studentId, _tenantId, "test-student-identity", "Student", null, null);
            identityDb.TenantUsers.Add(tenantUser);
            await identityDb.SaveChangesAsync();

            var studentRole = Principal.Create(
                studentRolePrincipalId,
                "student",
                "",
                "Student",
                PrincipalType.Role,
                principalScope: null,
                tenantId: Guid.Empty).Value;
            var tenantArn = ResourceArn.ForTenant(_tenantId);
            var assignment = TenantUserPrincipalAssignment.Create(
                _tenantId,
                tenantUser,
                studentRole,
                tenantArn.ToString(),
                DateTime.UtcNow).Value;
            identityDb.TenantPrincipalAssignments.Add(assignment);
            await identityDb.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task EnsurePrincipalWithPolicyAsync(
        AppDbContext db,
        Guid id,
        string username,
        string name,
        string scopePattern,
        Guid managedPolicyId)
    {
        var existing = await db.Principals
            .IgnoreQueryFilters()
            .Include(p => p.ManagedPolicies)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (existing is not null) return;

        var policy = await db.ManagedPolicies.FirstAsync(p => p.Id == managedPolicyId);
        var model = new PrincipalDataModel
        {
            Id = id,
            Username = username,
            PasswordHash = "hash",
            Name = name,
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = scopePattern,
            TenantId = _tenantId,
            IsDeleted = false,
            ManagedPolicies = [policy]
        };
        db.Principals.Add(model);
        await db.SaveChangesAsync();
    }

    private HttpClient CreateClientFor(Guid userId, string authMethod = "Principal")
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", _tenantId.ToString());
        return client;
    }

    private HttpClient CreateAnonymousClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        client.DefaultRequestHeaders.Add("X-TenantId", _tenantId.ToString());
        return client;
    }

    private static AssessmentContent McqContent(string questionId, string prompt = "2+2?") =>
        new()
        {
            Version = "1.0",
            Items =
            [
                new AssessmentItem
                {
                    Id = questionId,
                    Type = ItemType.Question,
                    QuestionType = QuestionType.MCQ,
                    Points = 10m,
                    RenderData = new { text = prompt, latex = @"\frac{1}{2}" },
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

    private sealed record CreatedIdResponse(Guid Id);

    [Fact]
    public async Task ReadEndpoints_RejectAnonymousAndStudents_AllowStaff()
    {
        var teacherClient = CreateClientFor(_teacherId);
        var createResp = await teacherClient.PostAsJsonAsync("/assessments", new
        {
            title = "Secret Quiz",
            description = "Draft quiz",
            type = "MCQ",
            passingScore = 5,
            initialContent = McqContent("q1")
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>();

        // Anonymous rejected (401/403)
        var anon = CreateAnonymousClient();
        var anonList = await anon.GetAsync("/assessments");
        anonList.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        var anonGet = await anon.GetAsync($"/assessments/{created!.Id}");
        anonGet.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        // Student rejected (403)
        var student = CreateClientFor(_studentId, authMethod: "TenantUser");
        (await student.GetAsync("/assessments")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await student.GetAsync($"/assessments/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Staff allowed (200)
        var staffList = await teacherClient.GetAsync("/assessments?page=1&perPage=10&status=Draft");
        staffList.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await staffList.Content.ReadFromJsonAsync<PagedResult<AssessmentDto>>();
        paged!.Items.Should().Contain(a => a.Id == created.Id);

        var staffGet = await teacherClient.GetAsync($"/assessments/{created.Id}");
        staffGet.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ListAssessments_ValidatesStatusAndPagination()
    {
        var teacher = CreateClientFor(_teacherId);

        (await teacher.GetAsync("/assessments?page=0&perPage=10")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments?page=1&perPage=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments?page=1&perPage=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments?status=Bogus")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("Handwritten")]
    [InlineData("Hybrid")]
    public async Task UnsupportedTypes_Return400UnsupportedType_OnCreateAndUpdateContent(string type)
    {
        var teacher = CreateClientFor(_teacherId);

        var createResp = await teacher.PostAsJsonAsync("/assessments", new
        {
            title = $"Unsupported {type}",
            type,
            passingScore = 5
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var createBody = await createResp.Content.ReadAsStringAsync();
        createBody.Should().Contain("Assessment.UnsupportedType");

        // Seed an existing legacy Handwritten/Hybrid row directly in DB to verify UpdateContent guard
        var legacyId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var ambient = scope.ServiceProvider.GetRequiredService<IAmbientTenantContext>();
            using var _ = ambient.Push(_tenantId);
            var db = scope.ServiceProvider.GetRequiredService<AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext>();
            var assessmentType = Enum.Parse<AssessmentType>(type);
            var legacy = Assessment.Create(legacyId, _tenantId, $"Legacy {type}", null, assessmentType, 5m).Value;
            db.Assessments.Add(legacy);
            await db.SaveChangesAsync();
        }

        var updateResp = await teacher.PutAsJsonAsync($"/assessments/{legacyId}/content", new
        {
            content = McqContent("q1")
        });
        updateResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var updateBody = await updateResp.Content.ReadAsStringAsync();
        updateBody.Should().Contain("Assessment.UnsupportedType");
    }

    [Fact]
    public async Task Create_PropagatesInvalidInitialContent_AndContentUpdatesIncrementVersion()
    {
        var worker = CreateClientFor(_courseWorkerId);

        // Invalid initialContent rejected with 400
        var badCreate = await worker.PostAsJsonAsync("/assessments", new
        {
            title = "Bad Initial",
            type = "MCQ",
            passingScore = 5,
            initialContent = new AssessmentContent
            {
                Version = "1.0",
                Items =
                [
                    new AssessmentItem
                    {
                        Id = "q1",
                        Type = ItemType.Question,
                        QuestionType = QuestionType.Handwritten,
                        RenderData = new { text = "Essay" }
                    }
                ]
            }
        });
        badCreate.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Valid create without content
        var createResp = await worker.PostAsJsonAsync("/assessments", new
        {
            title = "Versioned Quiz",
            type = "MCQ",
            passingScore = 5
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;

        // Three content updates -> versions 1, 2, 3
        (await worker.PutAsJsonAsync($"/assessments/{id}/content", new { content = McqContent("q1", "V1") })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await worker.PutAsJsonAsync($"/assessments/{id}/content", new { content = McqContent("q2", "V2") })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await worker.PutAsJsonAsync($"/assessments/{id}/content", new { content = McqContent("q3", "V3") })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var latest = await worker.GetFromJsonAsync<AssessmentDetailsDto>($"/assessments/{id}");
        latest!.VersionNumber.Should().Be(3);

        var v1 = await worker.GetFromJsonAsync<AssessmentDetailsDto>($"/assessments/{id}?version=1");
        v1!.VersionNumber.Should().Be(1);
        v1.Content!.Items.Single().Id.Should().Be("q1");

        var v2 = await worker.GetFromJsonAsync<AssessmentDetailsDto>($"/assessments/{id}?version=2");
        v2!.VersionNumber.Should().Be(2);
        v2.Content!.Items.Single().Id.Should().Be("q2");

        var vMissing = await worker.GetAsync($"/assessments/{id}?version=99");
        vMissing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LifecyclePermissionsAndTransitions_WorkEndToEnd()
    {
        var worker = CreateClientFor(_courseWorkerId);
        var teacher = CreateClientFor(_teacherId);
        var manager = CreateClientFor(_courseManagerId);

        // CourseWorker creates and updates metadata
        var createResp = await worker.PostAsJsonAsync("/assessments", new
        {
            title = "Lifecycle Quiz",
            description = "Initial",
            type = "MCQ",
            passingScore = 10
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;

        var editResp = await worker.PutAsJsonAsync($"/assessments/{id}", new
        {
            title = "Lifecycle Quiz Updated",
            description = "Updated",
            passingScore = 15
        });
        editResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // CourseWorker gets 403 on publish and archive
        (await worker.PatchAsync($"/assessments/{id}/publish", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await worker.PatchAsync($"/assessments/{id}/archive", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Teacher cannot publish with no content -> 400 Assessment.NoContent
        var publishEmpty = await teacher.PatchAsync($"/assessments/{id}/publish", null);
        publishEmpty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await publishEmpty.Content.ReadAsStringAsync()).Should().Contain("Assessment.NoContent");

        // Add MCQ content and publish
        (await worker.PutAsJsonAsync($"/assessments/{id}/content", new { content = McqContent("q1") })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await teacher.PatchAsync($"/assessments/{id}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Publishing again -> 409 Assessment.Status
        var publishTwice = await manager.PatchAsync($"/assessments/{id}/publish", null);
        publishTwice.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await publishTwice.Content.ReadAsStringAsync()).Should().Contain("Assessment.Status");

        // Manager archives Published -> Archived
        (await manager.PatchAsync($"/assessments/{id}/archive", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Archiving again -> 409 Assessment.Status
        var archiveTwice = await teacher.PatchAsync($"/assessments/{id}/archive", null);
        archiveTwice.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await archiveTwice.Content.ReadAsStringAsync()).Should().Contain("Assessment.Status");

        // Publishing archived -> 409 Assessment.Status
        var publishArchived = await teacher.PatchAsync($"/assessments/{id}/publish", null);
        publishArchived.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Updating metadata on archived -> 409 Assessment.Status
        var editArchived = await teacher.PutAsJsonAsync($"/assessments/{id}", new
        {
            title = "Nope",
            passingScore = 10
        });
        editArchived.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await editArchived.Content.ReadAsStringAsync()).Should().Contain("Assessment.Status");

        // Unknown id -> 404
        (await teacher.PutAsJsonAsync($"/assessments/{Guid.NewGuid()}", new { title = "Missing", passingScore = 1 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await teacher.PatchAsync($"/assessments/{Guid.NewGuid()}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await teacher.PatchAsync($"/assessments/{Guid.NewGuid()}/archive", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
