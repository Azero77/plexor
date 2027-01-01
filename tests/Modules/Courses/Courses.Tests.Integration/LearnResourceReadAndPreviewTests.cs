using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Aggregates.Subject;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Documents.Application.Models;
using AlphaZero.Modules.Documents.Application.Services;
using AlphaZero.Modules.Documents.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Shared.Domain;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using Courses.Tests.Integration.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AssessmentsAppDbContext = AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext;
using DocumentsAppDbContext = AlphaZero.Modules.Documents.Infrastructure.Persistance.AppDbContext;
using AssessmentType = AlphaZero.Modules.Courses.Domain.Aggregates.Courses.AssessmentType;
using Xunit;

namespace Courses.Tests.Integration;

public class LearnResourceApiFactory : RealIamEnrollmentApiFactory
{
    public const string PublicCdnDomain = "https://public-cdn.test.local";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<Aspire.Shared.AWSResources>();
            services.AddSingleton(new Aspire.Shared.AWSResources
            {
                VideoProgressQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue" },
                VideoFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-failed" },
                VideoPublishedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-pub" },
                DocumentUploadedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc" },
                DocumentProcessingCompletedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-completed" },
                DocumentProcessingFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-failed" },
                DocumentPublicCdnDomain = PublicCdnDomain
            });

            services.RemoveAllKeyed<IDocumentStorageService>(StorageType.OutputPrivate);
            services.AddKeyedSingleton<IDocumentStorageService>(StorageType.OutputPrivate, new FakeOutputPrivateDocumentStorageService());
        });
    }

    private sealed class FakeOutputPrivateDocumentStorageService : IDocumentStorageService
    {
        public Task<string> GenerateDownloadPresignedUrlAsync(string key, string fileName, TimeSpan expiresIn, string? contentType = null) =>
            Task.FromResult($"https://signed.test.local/{key}?ttl={(int)expiresIn.TotalSeconds}");

        public Task<string> GenerateUploadPresignedUrlAsync(string key, string contentType, TimeSpan expiresIn, Dictionary<string, string>? metadata = null, bool isPublic = false) =>
            throw new NotSupportedException();

        public Task DeleteObjectAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

/// <summary>
/// Real-IAM (Testing:BypassIAM=false) integration tests for ticket #165 (T7, ADR-0020):
/// - GET /learn/courses/{courseId}/resources/{resourceId} across all 4 types
/// - GET /learn/courses/{courseId}/resources/{resourceId}/preview (AllowAnonymous)
/// - Cache-Control: no-store on signed URLs and assessment responses
/// - Fail-closed denials and downstream errors with no partial data
/// </summary>
[Collection("Integration")]
public class LearnResourceReadAndPreviewTests : IClassFixture<LearnResourceApiFactory>, IDisposable
{
    private readonly LearnResourceApiFactory _factory;
    private readonly HttpClient _client;

    public LearnResourceReadAndPreviewTests(LearnResourceApiFactory factory, ApiFactory primaryFactory)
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

    private void ActAs(Guid tenantId, Guid? userId, string? authMethod = null)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        if (userId.HasValue)
            _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.Value.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        if (!string.IsNullOrWhiteSpace(authMethod))
            _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
    }

    private async Task SeedStudentCourseViewPolicyAsync(Guid tenantId, Guid studentId, Guid courseId)
    {
        var roleId = Guid.NewGuid();
        var policyId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var identityScope = identityModule.CreateScope();
        var identityDb = identityScope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var statement = ManagedPolicyStatement.Create("AllowCourseView", ["courses:View"], true).Value;
        var managedPolicy = new ManagedPolicy(policyId, $"StudentLearnView-{policyId:N}", [statement]);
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

    private async Task SeedEnrollmentAsync(Guid tenantId, Guid studentId, Guid courseId, DateTime? accessExpiresOn = null)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestTenantProvider>().CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, studentId, courseId, accessExpiresOn).Value;
        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedDocumentAsync(Guid tenantId, string title, bool isPublic, string? variantName = null, string? variantKey = null)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestTenantProvider>().CurrentTenantId = tenantId;
        var docDb = scope.ServiceProvider.GetRequiredService<DocumentsAppDbContext>();

        var docId = Guid.NewGuid();
        var s3Key = $"documents/{tenantId}/{docId}/original.pdf";
        var doc = Document.Create(docId, tenantId, title, null, "pdf", s3Key, 4096, null, isPublic, DateTime.UtcNow).Value;

        if (!string.IsNullOrEmpty(variantName) && !string.IsNullOrEmpty(variantKey))
        {
            var metaJson = JsonSerializer.Serialize(new
            {
                Variants = new Dictionary<string, string>
                {
                    ["original"] = s3Key,
                    [variantName] = variantKey
                }
            });
            doc.ProcessingCompleted(metaJson, DateTime.UtcNow);
        }

        docDb.Documents.Add(doc);
        await docDb.SaveChangesAsync();
        return docId;
    }

    private async Task<Guid> SeedPublishedMcqAssessmentAsync(Guid tenantId, string title)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestTenantProvider>().CurrentTenantId = tenantId;
        var aDb = scope.ServiceProvider.GetRequiredService<AssessmentsAppDbContext>();

        var assessment = Assessment.Create(
            Guid.NewGuid(), tenantId, title, "Test quiz",
            AlphaZero.Modules.Assessments.Domain.Enums.AssessmentType.MCQ, 5m).Value;

        var content = new AssessmentContent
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
                        Rubric = "Secret rubric",
                        AiHint = "Secret hint",
                        ShuffleOptions = true
                    }
                }
            ]
        };

        assessment.UpdateContent(content, new McqAssessmentValidator()).IsError.Should().BeFalse();
        assessment.Publish().IsError.Should().BeFalse();
        aDb.Assessments.Add(assessment);
        await aDb.SaveChangesAsync();
        return assessment.Id;
    }

    private async Task<int> CountSubmissionsAsync(Guid tenantId, Guid studentId, Guid courseId)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestTenantProvider>().CurrentTenantId = tenantId;
        var aDb = scope.ServiceProvider.GetRequiredService<AssessmentsAppDbContext>();
        return await aDb.Submissions
            .AsNoTracking()
            .CountAsync(s => s.TenantId == tenantId && s.StudentId == studentId && s.CourseId == courseId);
    }

    private async Task<(Guid CourseId, Dictionary<string, Guid> ResourceIds)> SeedRichCourseAsync(
        Guid tenantId,
        bool publish,
        Guid? privateDocId = null,
        Guid? publicDocId = null,
        Guid? practiceAssessmentId = null,
        Guid? midtermAssessmentId = null,
        bool previewResources = false,
        string? privateDocVariant = null)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestTenantProvider>().CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = Subject.Create(Guid.NewGuid(), tenantId, "Science", "Science subject").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, "Learn Read Course", "Desc", subject.Id).Value;
        course.AddSection("Section 1");
        var section = course.Sections.First();

        var ids = new Dictionary<string, Guid>();

        var articleContent = JsonSerializer.SerializeToElement("Welcome to the article!");
        var articleRes = new ArticleCurriculumResource(Guid.NewGuid(), 0, articleContent, isPreview: previewResources);
        var articleItem = course.AddItem(section.Id, "Article", ResourceType.Article, [articleRes]).Value;
        course.ActivateCurriculumBit(articleItem.BitIndex);
        ids["article"] = articleRes.Id;

        var videoAsset = VideoCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForVideo(tenantId, Guid.NewGuid()), "Video", course.Id).Value;
        videoAsset.UpdateStreamingInfo(TimeSpan.FromSeconds(185), "videos/hls/master.m3u8", "https://cdn.test/thumb.jpg");
        videoAsset.MarkAvailable();
        db.CourseAssets.Add(videoAsset);
        var videoRes = new VideoCurriculumResource(Guid.NewGuid(), 0, videoAsset.Id, durationSeconds: 185, isPreview: previewResources);
        var videoItem = course.AddItem(section.Id, "Video", ResourceType.Video, [videoRes]).Value;
        course.ActivateCurriculumBit(videoItem.BitIndex);
        ids["video"] = videoRes.Id;

        if (privateDocId.HasValue)
        {
            var docAsset = DocumentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, privateDocId.Value),
                "Private Doc", course.Id, "priv.pdf", 4096, "application/pdf").Value;
            docAsset.MarkAvailable();
            db.CourseAssets.Add(docAsset);
            var docRes = new DocumentCurriculumResource(
                Guid.NewGuid(), 0, "Private Doc", docAsset.Id, "pdf", isPublic: false,
                variantName: privateDocVariant, isPreview: previewResources);
            var docItem = course.AddItem(section.Id, "Private Doc", ResourceType.Document, [docRes]).Value;
            course.ActivateCurriculumBit(docItem.BitIndex);
            ids["privateDoc"] = docRes.Id;
        }

        if (publicDocId.HasValue)
        {
            var pubAsset = DocumentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, publicDocId.Value),
                "Public Doc", course.Id, "pub.pdf", 4096, "application/pdf").Value;
            pubAsset.MarkAvailable();
            db.CourseAssets.Add(pubAsset);
            var pubRes = new DocumentCurriculumResource(
                Guid.NewGuid(), 0, "Public Doc", pubAsset.Id, "pdf", isPublic: true, isPreview: true);
            var pubItem = course.AddItem(section.Id, "Public Doc", ResourceType.Document, [pubRes]).Value;
            course.ActivateCurriculumBit(pubItem.BitIndex);
            ids["publicDoc"] = pubRes.Id;
        }

        if (practiceAssessmentId.HasValue)
        {
            var pAsset = AssessmentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForAssessment(tenantId, practiceAssessmentId.Value),
                "Practice", course.Id, 1, AssessmentType.Practice).Value;
            pAsset.MarkAvailable();
            db.CourseAssets.Add(pAsset);
            var pRes = new AssessmentCurriculumResource(Guid.NewGuid(), 0, pAsset.Id);
            var pItem = course.AddItem(section.Id, "Practice", ResourceType.Assessment, [pRes]).Value;
            course.ActivateCurriculumBit(pItem.BitIndex);
            ids["practice"] = pRes.Id;
        }

        if (midtermAssessmentId.HasValue)
        {
            var mAsset = AssessmentCourseAsset.Create(
                Guid.NewGuid(), tenantId, ResourceArn.ForAssessment(tenantId, midtermAssessmentId.Value),
                "Midterm", course.Id, 1, AssessmentType.Midterm).Value;
            mAsset.MarkAvailable();
            db.CourseAssets.Add(mAsset);
            var mRes = new AssessmentCurriculumResource(Guid.NewGuid(), 0, mAsset.Id);
            var mItem = course.AddItem(section.Id, "Midterm", ResourceType.Assessment, [mRes]).Value;
            course.ActivateCurriculumBit(mItem.BitIndex);
            ids["midterm"] = mRes.Id;
        }

        if (publish)
        {
            course.AddPlan("Standard", Guid.NewGuid()).IsError.Should().BeFalse();
            course.SubmitForReview().IsError.Should().BeFalse();
            course.Approve().IsError.Should().BeFalse();
            course.Publish().IsError.Should().BeFalse();
        }

        db.Courses.Add(course);
        await db.SaveChangesAsync();
        return (course.Id, ids);
    }

    [Fact]
    public async Task LearnRead_AllFourTypes_EnrolledAuthorizedStudent_ReturnsExpectedPayloadsAndHeaders()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var privateDocId = await SeedDocumentAsync(
            tenantId, "Handout", isPublic: false,
            variantName: "mobile", variantKey: $"documents/{tenantId}/handout-mobile.pdf");
        var practiceId = await SeedPublishedMcqAssessmentAsync(tenantId, "Practice Quiz");
        var midtermId = await SeedPublishedMcqAssessmentAsync(tenantId, "Midterm Exam");

        var (courseId, ids) = await SeedRichCourseAsync(
            tenantId, publish: true,
            privateDocId: privateDocId,
            practiceAssessmentId: practiceId,
            midtermAssessmentId: midtermId,
            privateDocVariant: "mobile");

        await SeedEnrollmentAsync(tenantId, studentId, courseId);
        await SeedStudentCourseViewPolicyAsync(tenantId, studentId, courseId);

        ActAs(tenantId, studentId, "TenantUser");

        // Article
        var articleResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["article"]}");
        articleResp.StatusCode.Should().Be(HttpStatusCode.OK, await articleResp.Content.ReadAsStringAsync());
        var articleBody = (await articleResp.Content.ReadFromJsonAsync<LearnResourceResponse>())!;
        articleBody.Type.Should().Be("article");
        articleBody.Article!.Text.Should().Be("Welcome to the article!");

        // Private Document with variant & 600s signed URL + Cache-Control: no-store
        var docResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["privateDoc"]}");
        docResp.StatusCode.Should().Be(HttpStatusCode.OK, await docResp.Content.ReadAsStringAsync());
        docResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var docBody = (await docResp.Content.ReadFromJsonAsync<LearnResourceResponse>())!;
        docBody.Type.Should().Be("document");
        docBody.Document!.IsPublic.Should().BeFalse();
        docBody.Document.DownloadUrl.Should().Contain("handout-mobile.pdf").And.Contain("ttl=600");
        docBody.Document.ExpiresAt.Should().NotBeNull();

        // Video (duration & thumbnail, NO streaming URL)
        var videoResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["video"]}");
        videoResp.StatusCode.Should().Be(HttpStatusCode.OK, await videoResp.Content.ReadAsStringAsync());
        var videoRaw = await videoResp.Content.ReadAsStringAsync();
        videoRaw.Should().NotContain("m3u8");
        var videoBody = JsonSerializer.Deserialize<LearnResourceResponse>(videoRaw, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        videoBody.Type.Should().Be("video");
        videoBody.Video!.DurationSeconds.Should().Be(185);
        videoBody.Video.ThumbnailUrl.Should().Be("https://cdn.test/thumb.jpg");

        // Practice Assessment: returns sanitized questions immediately, creates NO attempt, Cache-Control: no-store
        var practiceResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["practice"]}");
        practiceResp.StatusCode.Should().Be(HttpStatusCode.OK, await practiceResp.Content.ReadAsStringAsync());
        practiceResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var practiceRaw = await practiceResp.Content.ReadAsStringAsync();
        practiceRaw.Should().NotContain("Secret rubric").And.NotContain("Secret hint").And.NotContain("correctChoiceId");
        var practiceBody = JsonSerializer.Deserialize<LearnResourceResponse>(practiceRaw, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        practiceBody.Type.Should().Be("assessment");
        practiceBody.Assessment!.PlacementAssessmentType.Should().Be("Practice");
        practiceBody.Assessment.Questions.Should().NotBeNull();
        practiceBody.Assessment.Questions!.Items.Should().HaveCount(1);

        // Midterm Assessment (no active attempt): questions withheld, creates NO attempt, Cache-Control: no-store
        var midtermResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["midterm"]}");
        midtermResp.StatusCode.Should().Be(HttpStatusCode.OK, await midtermResp.Content.ReadAsStringAsync());
        midtermResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var midtermBody = (await midtermResp.Content.ReadFromJsonAsync<LearnResourceResponse>())!;
        midtermBody.Type.Should().Be("assessment");
        midtermBody.Assessment!.PlacementAssessmentType.Should().Be("Midterm");
        midtermBody.Assessment.Questions.Should().BeNull();

        (await CountSubmissionsAsync(tenantId, studentId, courseId)).Should().Be(0);
    }

    [Fact]
    public async Task LearnRead_UnenrolledFailsClosedWith403_AndPastAccessExpiresOnAloneDoesNotGateCourses()
    {
        var tenantId = Guid.NewGuid();
        var unenrolledStudent = Guid.NewGuid();
        var pastAccessWindowStudent = Guid.NewGuid();
        var (courseId, ids) = await SeedRichCourseAsync(tenantId, publish: true);

        await SeedStudentCourseViewPolicyAsync(tenantId, unenrolledStudent, courseId);
        await SeedStudentCourseViewPolicyAsync(tenantId, pastAccessWindowStudent, courseId);
        await SeedEnrollmentAsync(tenantId, pastAccessWindowStudent, courseId, DateTime.UtcNow.AddMinutes(-10));

        ActAs(tenantId, unenrolledStudent, "TenantUser");
        var unenrolledResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["article"]}");
        unenrolledResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await unenrolledResp.Content.ReadAsStringAsync()).Should().NotContain("Welcome to the article!");

        // ADR-0021: Courses checks Enrollment.Status only; Identity enforces assignment expiry.
        ActAs(tenantId, pastAccessWindowStudent, "TenantUser");
        var pastWindowResp = await _client.GetAsync($"/learn/courses/{courseId}/resources/{ids["article"]}");
        pastWindowResp.StatusCode.Should().Be(HttpStatusCode.OK, await pastWindowResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LearnPreview_EnforcesPublishedAndPreviewFlags_ServesPublicAndPrivateDocs_RejectsAssessment()
    {
        var tenantId = Guid.NewGuid();
        var privateDocId = await SeedDocumentAsync(tenantId, "Private Preview", isPublic: false);
        var publicDocId = await SeedDocumentAsync(tenantId, "Public Preview", isPublic: true);
        var practiceId = await SeedPublishedMcqAssessmentAsync(tenantId, "No Preview Quiz");

        var (pubCourseId, pubIds) = await SeedRichCourseAsync(
            tenantId, publish: true,
            privateDocId: privateDocId,
            publicDocId: publicDocId,
            practiceAssessmentId: practiceId,
            previewResources: true);
        var (draftCourseId, draftIds) = await SeedRichCourseAsync(tenantId, publish: false, previewResources: true);
        var (nonPrevCourseId, nonPrevIds) = await SeedRichCourseAsync(tenantId, publish: true, previewResources: false);

        // Anonymous caller
        ActAs(tenantId, userId: null);

        // Published + preview article
        var okArticle = await _client.GetAsync($"/learn/courses/{pubCourseId}/resources/{pubIds["article"]}/preview");
        okArticle.StatusCode.Should().Be(HttpStatusCode.OK);

        // Published + preview private document -> 600s signed URL + Cache-Control: no-store
        var okPrivDoc = await _client.GetAsync($"/learn/courses/{pubCourseId}/resources/{pubIds["privateDoc"]}/preview");
        okPrivDoc.StatusCode.Should().Be(HttpStatusCode.OK, await okPrivDoc.Content.ReadAsStringAsync());
        okPrivDoc.Headers.CacheControl?.NoStore.Should().BeTrue();
        var privBody = (await okPrivDoc.Content.ReadFromJsonAsync<LearnResourceResponse>())!;
        privBody.Document!.DownloadUrl.Should().Contain("ttl=600");
        privBody.Document.ExpiresAt.Should().NotBeNull();

        // Published + preview public document -> public CDN URL, ExpiresAt == null, no no-store
        var okPubDoc = await _client.GetAsync($"/learn/courses/{pubCourseId}/resources/{pubIds["publicDoc"]}/preview");
        okPubDoc.StatusCode.Should().Be(HttpStatusCode.OK, await okPubDoc.Content.ReadAsStringAsync());
        (okPubDoc.Headers.CacheControl?.NoStore ?? false).Should().BeFalse();
        var pubBody = (await okPubDoc.Content.ReadFromJsonAsync<LearnResourceResponse>())!;
        pubBody.Document!.IsPublic.Should().BeTrue();
        pubBody.Document.DownloadUrl.Should().StartWith(LearnResourceApiFactory.PublicCdnDomain);
        pubBody.Document.ExpiresAt.Should().BeNull();

        // Rejections
        (await _client.GetAsync($"/learn/courses/{draftCourseId}/resources/{draftIds["article"]}/preview"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/learn/courses/{nonPrevCourseId}/resources/{nonPrevIds["article"]}/preview"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/learn/courses/{pubCourseId}/resources/{pubIds["practice"]}/preview"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
