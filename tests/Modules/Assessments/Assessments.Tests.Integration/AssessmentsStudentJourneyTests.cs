using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Assessments.Tests.Integration.Abstractions;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Assessments.Tests.Integration;

[Collection("AssessmentsApi")]
public sealed class AssessmentsStudentJourneyTests : IAsyncLifetime
{
    private readonly AssessmentsApiFactory _factory;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _teacherId = Guid.NewGuid();
    private readonly Guid _student1Id = Guid.NewGuid();
    private readonly Guid _student2Id = Guid.NewGuid();

    private static readonly Guid TeacherAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid StudentRolePrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public AssessmentsStudentJourneyTests(AssessmentsApiFactory factory)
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
        await EnsurePrincipalWithPolicyAsync(identityDb, _teacherId, $"tc-{_teacherId:N}"[..16], "Teacher", scopePattern, TeacherAccessPolicyId);
        await EnsureStudentWithRoleAsync(identityDb, _student1Id, $"student1-{_student1Id:N}");
        await EnsureStudentWithRoleAsync(identityDb, _student2Id, $"student2-{_student2Id:N}");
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
        db.Principals.Add(new PrincipalDataModel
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
        });
        await db.SaveChangesAsync();
    }

    private async Task EnsureStudentWithRoleAsync(AppDbContext db, Guid studentId, string externalIdentity)
    {
        var existing = await db.TenantUsers.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == studentId);
        if (existing is not null) return;

        var tenantUser = TenantUser.Hydrate(studentId, _tenantId, externalIdentity, "Student", null, null);
        db.TenantUsers.Add(tenantUser);
        await db.SaveChangesAsync();

        var studentRole = Principal.Create(
            StudentRolePrincipalId,
            "student",
            "",
            "Student",
            PrincipalType.Role,
            principalScope: null,
            tenantId: Guid.Empty).Value;

        var assignment = TenantUserPrincipalAssignment.Create(
            _tenantId,
            tenantUser,
            studentRole,
            ResourceArn.ForTenant(_tenantId).ToString(),
            DateTime.UtcNow).Value;
        db.TenantPrincipalAssignments.Add(assignment);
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

    private static AssessmentContent McqContent() =>
        new()
        {
            Version = "1.0",
            Items =
            [
                new AssessmentItem
                {
                    Id = "q1",
                    Type = ItemType.Question,
                    QuestionType = QuestionType.MCQ,
                    Points = 10m,
                    RenderData = new { text = "2+2?" },
                    GradingData = new GradingData
                    {
                        Choices =
                        [
                            new Choice { Id = "a", RenderData = new { text = "3" } },
                            new Choice { Id = "b", RenderData = new { text = "4" } }
                        ],
                        CorrectChoiceId = "b",
                        Rubric = "Pick 4",
                        AiHint = "Basic addition"
                    }
                }
            ]
        };

    private sealed record CreatedIdResponse(Guid Id);
    private sealed record SubmitResponseDto(decimal? Score, bool? Passed, string Status);

    private sealed class GradingEventCapture : IPublishObserver
    {
        public ConcurrentQueue<AssessmentGradingCompletedIntegrationEvent> Events { get; } = new();
        public Task PrePublish<T>(PublishContext<T> context) where T : class => Task.CompletedTask;
        public Task PostPublish<T>(PublishContext<T> context) where T : class
        {
            if (context.Message is AssessmentGradingCompletedIntegrationEvent evt)
                Events.Enqueue(evt);
            return Task.CompletedTask;
        }
        public Task PublishFault<T>(PublishContext<T> context, Exception exception) where T : class => Task.CompletedTask;
    }

    [Fact]
    public async Task StudentJourney_StartIdempotentSubmitReviewAndRetake_WithRealIAM()
    {
        var teacher = CreateClientFor(_teacherId);
        var student1 = CreateClientFor(_student1Id, authMethod: "TenantUser");
        var student2 = CreateClientFor(_student2Id, authMethod: "TenantUser");

        var bus = _factory.Services.GetRequiredService<IBus>();
        var capture = new GradingEventCapture();
        using var observerHandle = bus.ConnectPublishObserver(capture);

        // 1. Teacher creates and publishes MCQ assessment
        var createResp = await teacher.PostAsJsonAsync("/assessments", new
        {
            title = "Student Journey Quiz",
            description = "Basic math",
            type = "MCQ",
            passingScore = 10,
            initialContent = McqContent()
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var assessmentId = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;
        (await teacher.PatchAsync($"/assessments/{assessmentId}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // 2. Student starts quiz -> 201 Created, Location header, answer key stripped
        var startResp = await student1.PostAsync($"/assessments/{assessmentId}/submissions", null);
        startResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var startJson = await startResp.Content.ReadAsStringAsync();
        startJson.Should().NotContain("correctChoiceId");
        startJson.Should().NotContain("Pick 4");
        startJson.Should().NotContain("Basic addition");

        using var startDoc = JsonDocument.Parse(startJson);
        var submissionId = startDoc.RootElement.GetProperty("submissionId").GetGuid();
        startResp.Headers.Location!.ToString().Should().EndWith($"/assessments/submissions/{submissionId}");
        startDoc.RootElement.GetProperty("status").GetString().Should().Be("InProgress");
        startDoc.RootElement.GetProperty("versionNumber").GetInt32().Should().Be(1);

        // 3. Idempotent retry -> 200 OK same submissionId
        var retryResp = await student1.PostAsync($"/assessments/{assessmentId}/submissions", null);
        retryResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var retryDoc = JsonDocument.Parse(await retryResp.Content.ReadAsStringAsync());
        retryDoc.RootElement.GetProperty("submissionId").GetGuid().Should().Be(submissionId);

        // 4. Detail while InProgress -> correctChoiceId NOT revealed
        var inProgressDetailResp = await student1.GetAsync($"/assessments/submissions/{submissionId}");
        inProgressDetailResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var inProgressDetail = await inProgressDetailResp.Content.ReadFromJsonAsync<SubmissionDetailDto>();
        inProgressDetail!.Status.Should().Be("InProgress");
        inProgressDetail.Items.Single().CorrectChoiceId.Should().BeNull();

        // 5. Cross-student GET & submit -> 403 Forbidden
        (await student2.GetAsync($"/assessments/submissions/{submissionId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await student2.PostAsJsonAsync($"/assessments/submissions/{submissionId}/submit", new
        {
            responses = new { answers = new Dictionary<string, object> { ["q1"] = "b" } }
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 6. Null/missing responses or answers -> 400 (never 500)
        (await student1.PostAsJsonAsync($"/assessments/submissions/{submissionId}/submit", new { }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student1.PostAsJsonAsync($"/assessments/submissions/{submissionId}/submit", new { responses = (object?)null }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student1.PostAsJsonAsync($"/assessments/submissions/{submissionId}/submit", new { responses = new { answers = (object?)null } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 7. Owner submits correct answer -> 200 { score: 10, passed: true, status: "Graded" }
        var submitResp = await student1.PostAsJsonAsync($"/assessments/submissions/{submissionId}/submit", new
        {
            responses = new { answers = new Dictionary<string, object> { ["q1"] = "b" } }
        });
        submitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submitBody = await submitResp.Content.ReadFromJsonAsync<SubmitResponseDto>();
        submitBody!.Score.Should().Be(10m);
        submitBody.Passed.Should().BeTrue();
        submitBody.Status.Should().Be("Graded");

        // 8. Verify AssessmentGradingCompletedIntegrationEvent was emitted with EventId & TenantId
        capture.Events.Should().Contain(e =>
            e.EventId != Guid.Empty &&
            e.TenantId == _tenantId &&
            e.SubmissionId == submissionId &&
            e.AssessmentId == assessmentId &&
            e.StudentId == _student1Id &&
            e.Score == 10m &&
            e.IsSuccess);

        // 9. Owner reviews Graded submission -> correctChoiceId revealed
        var gradedDetail = await student1.GetFromJsonAsync<SubmissionDetailDto>($"/assessments/submissions/{submissionId}");
        gradedDetail!.Status.Should().Be("Graded");
        gradedDetail.Passed.Should().BeTrue();
        gradedDetail.PassingScore.Should().Be(10m);
        gradedDetail.TotalScore.Should().Be(10m);
        gradedDetail.Items.Single().CorrectChoiceId.Should().Be("b");
        gradedDetail.Items.Single().IsCorrect.Should().BeTrue();
        gradedDetail.Items.Single().PointsAwarded.Should().Be(10m);

        // 10. Teacher with assessments:ViewSubmissions can view submission detail
        var staffDetailResp = await teacher.GetAsync($"/assessments/submissions/{submissionId}");
        staffDetailResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // 11. Retake allowed once no InProgress exists
        var retakeResp = await student1.PostAsync($"/assessments/{assessmentId}/submissions", null);
        retakeResp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var retakeDoc = JsonDocument.Parse(await retakeResp.Content.ReadAsStringAsync());
        var retakeId = retakeDoc.RootElement.GetProperty("submissionId").GetGuid();
        retakeId.Should().NotBe(submissionId);

        var retakeSubmitResp = await student1.PostAsJsonAsync($"/assessments/submissions/{retakeId}/submit", new
        {
            responses = new { answers = new Dictionary<string, object> { ["q1"] = "a" } }
        });
        retakeSubmitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var retakeSubmitBody = await retakeSubmitResp.Content.ReadFromJsonAsync<SubmitResponseDto>();
        retakeSubmitBody!.Score.Should().Be(0m);
        retakeSubmitBody.Passed.Should().BeFalse();
        retakeSubmitBody.Status.Should().Be("Graded");

        // 12. Student /me history contains both own submissions only, with passed & passingScore
        var meResp = await student1.GetAsync($"/assessments/submissions/me?assessmentId={assessmentId}&page=1&perPage=10");
        meResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var mePaged = await meResp.Content.ReadFromJsonAsync<PagedResult<SubmissionSummaryDto>>();
        mePaged!.Items.Should().HaveCount(2);
        mePaged.Items.Should().OnlyContain(s => s.StudentId == _student1Id && s.PassingScore == 10m);

        var otherMe = await student2.GetFromJsonAsync<PagedResult<SubmissionSummaryDto>>($"/assessments/submissions/me?assessmentId={assessmentId}");
        otherMe!.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task StartSubmission_MasksUnpublishedAs404()
    {
        var teacher = CreateClientFor(_teacherId);
        var student = CreateClientFor(_student1Id, authMethod: "TenantUser");

        var createResp = await teacher.PostAsJsonAsync("/assessments", new
        {
            title = "Draft Quiz",
            type = "MCQ",
            passingScore = 5,
            initialContent = McqContent()
        });
        var id = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;

        (await student.PostAsync($"/assessments/{id}/submissions", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await student.PostAsync($"/assessments/{Guid.NewGuid()}/submissions", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListSubmissions_AndMe_ValidatePagingAndStatus()
    {
        var teacher = CreateClientFor(_teacherId);
        var student = CreateClientFor(_student1Id, authMethod: "TenantUser");

        (await teacher.GetAsync("/assessments/submissions?page=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments/submissions?perPage=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments/submissions?perPage=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await teacher.GetAsync("/assessments/submissions?status=InvalidStatus")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await student.GetAsync("/assessments/submissions/me?page=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student.GetAsync("/assessments/submissions/me?perPage=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student.GetAsync("/assessments/submissions/me?perPage=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student.GetAsync("/assessments/submissions/me?status=InvalidStatus")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Staff Principal cannot call student-only /me
        (await teacher.GetAsync("/assessments/submissions/me")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetSubmissionById_DoesNotEvaluateTenantUserAsPrincipal_OnIdCollision()
    {
        var teacher = CreateClientFor(_teacherId);
        var student1 = CreateClientFor(_student1Id, authMethod: "TenantUser");
        // Colliding identity: a TenantUser whose sub/UserId equals the staff Teacher's PrincipalId.
        // If GetSubmissionById confused auth_method via ToPrincipalDTO(), this caller would be
        // evaluated as the Teacher Principal and wrongly granted 200 OK instead of 403 Forbidden.
        var collidingTenantUser = CreateClientFor(_teacherId, authMethod: "TenantUser");

        var createResp = await teacher.PostAsJsonAsync("/assessments", new
        {
            title = "Auth Method Quiz",
            type = "MCQ",
            passingScore = 5,
            initialContent = McqContent()
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var assessmentId = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;
        (await teacher.PatchAsync($"/assessments/{assessmentId}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var startResp = await student1.PostAsync($"/assessments/{assessmentId}/submissions", null);
        startResp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var startDoc = JsonDocument.Parse(await startResp.Content.ReadAsStringAsync());
        var submissionId = startDoc.RootElement.GetProperty("submissionId").GetGuid();

        (await collidingTenantUser.GetAsync($"/assessments/submissions/{submissionId}")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await teacher.GetAsync($"/assessments/submissions/{submissionId}")).StatusCode
            .Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetSubmissionById_EnforcesParentAssessmentStaff_CrossAcademyIsolation_AndMissingIdMasking()
    {
        var teacher = CreateClientFor(_teacherId);
        var student1 = CreateClientFor(_student1Id, authMethod: "TenantUser");

        var createResp = await teacher.PostAsJsonAsync("/assessments", new
        {
            title = "Parent ARN Quiz",
            type = "MCQ",
            passingScore = 5,
            initialContent = McqContent()
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var assessmentId = (await createResp.Content.ReadFromJsonAsync<CreatedIdResponse>())!.Id;
        (await teacher.PatchAsync($"/assessments/{assessmentId}/publish", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var startResp = await student1.PostAsync($"/assessments/{assessmentId}/submissions", null);
        startResp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var startDoc = JsonDocument.Parse(await startResp.Content.ReadAsStringAsync());
        var submissionId = startDoc.RootElement.GetProperty("submissionId").GetGuid();

        // Teacher scoped ONLY to the parent assessment ARN (fails root fast-accept, succeeds on post-read parent ARN)
        var scopedTeacherId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var crossAcademyTeacherId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await EnsurePrincipalWithPolicyAsync(
                identityDb,
                scopedTeacherId,
                $"st-{scopedTeacherId:N}"[..16],
                "ScopedTeacher",
                $"az:assessment:{_tenantId:D}:assessment/{assessmentId:D}",
                TeacherAccessPolicyId);

            var policy = await identityDb.ManagedPolicies.FirstAsync(p => p.Id == TeacherAccessPolicyId);
            identityDb.Principals.Add(new PrincipalDataModel
            {
                Id = crossAcademyTeacherId,
                Username = $"xt-{crossAcademyTeacherId:N}"[..16],
                PasswordHash = "hash",
                Name = "CrossAcademyTeacher",
                PrincipalType = PrincipalType.User,
                PrincipalScopePattern = $"az:*:{otherTenantId:D}:*",
                TenantId = otherTenantId,
                IsDeleted = false,
                ManagedPolicies = [policy]
            });
            await identityDb.SaveChangesAsync();
        }

        var scopedTeacher = CreateClientFor(scopedTeacherId);
        (await scopedTeacher.GetAsync($"/assessments/submissions/{submissionId}")).StatusCode
            .Should().Be(HttpStatusCode.OK);

        // Cross-academy teacher passes pre-read in their own tenant; tenant filter hides foreign submission as 404
        var crossAcademyTeacher = _factory.CreateClient();
        crossAcademyTeacher.DefaultRequestHeaders.Add("X-Test-User-Id", crossAcademyTeacherId.ToString());
        crossAcademyTeacher.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");
        crossAcademyTeacher.DefaultRequestHeaders.Add("X-Test-Tenant-Id", otherTenantId.ToString());
        (await crossAcademyTeacher.GetAsync($"/assessments/submissions/{submissionId}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);

        // Missing ID is masked as 403 Forbidden (does not leak existence)
        (await student1.GetAsync($"/assessments/submissions/{Guid.NewGuid()}")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
    }
}
