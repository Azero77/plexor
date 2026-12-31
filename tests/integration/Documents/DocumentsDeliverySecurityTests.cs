using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AlphaZero.API;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Documents.Domain.Models;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using Aspire.Shared;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using Xunit;
using CoursesDbContext = AlphaZero.Modules.Courses.Infrastructure.Persistance.AppDbContext;
using DocumentsDbContext = AlphaZero.Modules.Documents.Infrastructure.Persistance.AppDbContext;
using IdentityDbContext = AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Documents.Tests.Integration;

public sealed class AllowAllTenantLifecycleGuard : ITenantLifecycleGuard
{
    public System.Collections.Concurrent.ConcurrentDictionary<Guid, ErrorOr.ErrorOr<ErrorOr.Success>> Overrides { get; } = new();

    public Task<ErrorOr.ErrorOr<ErrorOr.Success>> EnsureActiveAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Overrides.TryGetValue(tenantId, out var result)
            ? result
            : ErrorOr.Result.Success);
}

public sealed class HeaderTenantProvider(IHttpContextAccessor accessor) : ITenantProvider
{
    public static Guid? FallbackTenantId { get; set; }

    public Guid? GetTenant()
    {
        var ctx = accessor.HttpContext;
        if (ctx != null && ctx.Request.Headers.TryGetValue("X-TenantId", out var val) && Guid.TryParse(val, out var tid))
            return tid;
        if (ctx != null)
            return null;
        return FallbackTenantId;
    }
}

public sealed class DocumentsRealIamAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Context.Request.Headers.TryGetValue("X-Test-User-Id", out var userIdStr) ||
            !Guid.TryParse(userIdStr, out var userId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var authMethod = Context.Request.Headers.TryGetValue("X-Auth-Method", out var methodStr)
            ? methodStr.ToString()
            : nameof(AuthenticationMethod.Principal);

        var claims = new List<Claim>
        {
            new("sub", userId.ToString()),
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new("auth_method", authMethod),
            new(CustomClaimTypes.Name, "Documents Security Test Actor"),
            new(CustomClaimTypes.Username, $"doc-actor-{userId:N}"),
            new(CustomClaimTypes.PrincipalType, "User"),
            new(CustomClaimTypes.IsManaged, "false"),
            new(CustomClaimTypes.IsGlobal, "false")
        };

        if (Context.Request.Headers.TryGetValue("X-TenantId", out var tenantStr))
            claims.Add(new(CustomClaimTypes.TenantId, tenantStr.ToString()));

        if (Context.Request.Headers.TryGetValue("X-Principal-Scope", out var scopeStr))
            claims.Add(new(CustomClaimTypes.PrincipalScope, scopeStr.ToString()));

        var identity = new ClaimsIdentity(claims, "DocsRealIamTestScheme");
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "DocsRealIamTestScheme")));
    }
}

public sealed class DocumentsDeliveryApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_documents_delivery_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public string ConnectionString => _dbContainer.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _dbContainer.StartAsync();
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", ConnectionString);
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", ConnectionString);
        Environment.SetEnvironmentVariable("Testing:BypassIAM", "false");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("DatabaseSettings:ConnectionString", ConnectionString);
        builder.UseSetting("ConnectionStrings:alphazerodb", ConnectionString);
        builder.UseSetting("Testing:BypassIAM", "false");

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "DocsRealIamTestScheme";
                options.DefaultChallengeScheme = "DocsRealIamTestScheme";
            }).AddScheme<AuthenticationSchemeOptions, DocumentsRealIamAuthHandler>("DocsRealIamTestScheme", _ => { });

            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder("DocsRealIamTestScheme")
                    .RequireAuthenticatedUser()
                    .Build());

            services.RemoveAll<ITenantProvider>();
            services.AddHttpContextAccessor();
            services.AddScoped<ITenantProvider, HeaderTenantProvider>();

            services.RemoveAll<ITenantLifecycleGuard>();
            services.AddSingleton<ITenantLifecycleGuard, AllowAllTenantLifecycleGuard>();

            services.RemoveAll<IOptions<R2Options>>();
            services.AddSingleton(Options.Create(new R2Options
            {
                ServiceURL = "https://r2.test.local",
                AccessKeyId = "test-access-key",
                SecretAccessKey = "test-secret-key",
                PrivateBucketName = "test-private-bucket",
                PublicBucketName = "test-public-bucket"
            }));

            services.RemoveAll<AWSResources>();
            services.AddSingleton(new AWSResources
            {
                DocumentInputS3Private = new S3Settings { BucketName = "test-doc-input-private" },
                DocumentInputS3Public = new S3Settings { BucketName = "test-doc-input-public" },
                DocumentPublicCdnDomain = "https://public-cdn.test.local",
                DocumentPrivateCdnDomain = "https://private-cdn.test.local",
                VideoCdnDomain = "cdn.test.local",
                VideoProgressQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue" },
                VideoFailedQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-failed" },
                VideoPublishedQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-pub" },
                DocumentUploadedQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc" },
                DocumentProcessingCompletedQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-completed" },
                DocumentProcessingFailedQueue = new SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-failed" }
            });
        });
    }

    public new async Task DisposeAsync()
    {
        await _dbContainer.StopAsync();
        await base.DisposeAsync();
    }
}

public sealed class DocumentsDeliverySecurityTests : IClassFixture<DocumentsDeliveryApiFactory>
{
    private readonly DocumentsDeliveryApiFactory _factory;

    public DocumentsDeliverySecurityTests(DocumentsDeliveryApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<Guid> SeedPrincipalWithManagedPolicyAsync(Guid tenantId, string managedPolicyName)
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
            Username = $"doc_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hashed_pw",
            Name = $"{managedPolicyName} User",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            TenantId = tenantId,
            IsDeleted = false
        };
        dataModel.PrincipalPolicyAssignments.Add(new PrincipalPolicyAssignment
        {
            PrincipalId = principalId,
            ManagedPolicyId = policy.Id
        });

        identityDb.Principals.Add(dataModel);
        await identityDb.SaveChangesAsync();

        return principalId;
    }

    private async Task<Document> SeedDocumentAsync(
        Guid tenantId,
        string title,
        string fileType,
        bool isPublic,
        string? s3Key = null)
    {
        using var scope = _factory.Services.CreateScope();
        HeaderTenantProvider.FallbackTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<DocumentsDbContext>();

        var id = Guid.NewGuid();
        var key = s3Key ?? $"documents/{tenantId}/{id}/file.{fileType}";
        var doc = Document.Create(id, tenantId, title, "Test document", fileType, key, 1024, null, isPublic, DateTime.UtcNow).Value;
        db.Documents.Add(doc);
        await db.SaveChangesAsync();
        return doc;
    }

    private async Task SeedCourseWithDocumentAndEnrollmentAsync(
        Guid tenantId,
        Guid documentId,
        Guid enrolledStudentId)
    {
        using var scope = _factory.Services.CreateScope();
        HeaderTenantProvider.FallbackTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();

        var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
            Guid.NewGuid(), tenantId, $"Subject-{Guid.NewGuid():N}"[..16], "Desc").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, "Course With PDF", "Desc", subject.Id).Value;
        course.AddSection("Section 1");
        var section = course.Sections.First();

        var asset = DocumentCourseAsset.Create(
            Guid.NewGuid(), tenantId, ResourceArn.ForDocument(tenantId, documentId),
            "Worksheet", course.Id, "worksheet.pdf", 1024, "application/pdf").Value;
        asset.MarkAvailable();
        db.CourseAssets.Add(asset);

        var docResource = DocumentCurriculumResource.Create(
            Guid.NewGuid(), 0, "Worksheet", asset.Id, "pdf", isPublic: false).Value;
        var item = course.AddItem(section.Id, "PDF Lesson", ResourceType.Document, new[] { docResource });
        item.IsError.Should().BeFalse();
        course.ActivateCurriculumBit(item.Value.BitIndex);

        db.Courses.Add(course);
        db.Enrollments.Add(Enrollment.Create(Guid.NewGuid(), tenantId, enrolledStudentId, course.Id).Value);
        await db.SaveChangesAsync();
    }

    private HttpClient CreateActorClient(Guid tenantId, Guid userId, string authMethod)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Auth-Method", authMethod);
        client.DefaultRequestHeaders.Add("X-Principal-Scope", $"az:*:{tenantId}:*");
        return client;
    }

    [Fact]
    public async Task AnonymousCaller_PublicDocument_Returns200WithPublicCdnUrl_WithoutTenantHeader()
    {
        var tenantId = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Public Cover", "png", isPublic: true);

        var client = _factory.CreateClient();
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        json.GetProperty("url").GetString().Should().Be($"https://public-cdn.test.local/{doc.S3Key}");
    }

    [Fact]
    public async Task AnonymousCaller_PrivateDocument_Returns401()
    {
        var tenantId = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Student_ListDocuments_Returns403()
    {
        var tenantId = Guid.NewGuid();
        var studentPrincipalId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "StudentAccess");
        var client = CreateActorClient(tenantId, studentPrincipalId, nameof(AuthenticationMethod.Principal));

        var response = await client.GetAsync("/api/documents");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task EnrolledStudentWithoutDocumentsView_PrivatePdf_Returns403()
    {
        var tenantId = Guid.NewGuid();
        var enrolledStudent = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Lesson Handout", "pdf", isPublic: false);
        await SeedCourseWithDocumentAndEnrollmentAsync(tenantId, doc.Id, enrolledStudent);

        var client = CreateActorClient(tenantId, enrolledStudent, nameof(AuthenticationMethod.TenantUser));
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url?variantName=original");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UnenrolledStudent_PrivatePdf_Returns403()
    {
        var tenantId = Guid.NewGuid();
        var enrolledStudent = Guid.NewGuid();
        var outsiderStudent = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Course B PDF", "pdf", isPublic: false);
        await SeedCourseWithDocumentAndEnrollmentAsync(tenantId, doc.Id, enrolledStudent);

        var client = CreateActorClient(tenantId, outsiderStudent, nameof(AuthenticationMethod.TenantUser));
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task<Guid> SeedPrincipalWithActionsAsync(Guid tenantId, params string[] actions)
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

        var policyId = Guid.NewGuid();
        var statement = ManagedPolicyStatement.Create($"Allow-{policyId:N}"[..16], actions.ToList(), true).Value;
        var policy = new ManagedPolicy(policyId, $"TestPolicy-{policyId:N}"[..24], new List<ManagedPolicyStatement> { statement });
        identityDb.ManagedPolicies.Add(policy);

        var principalId = Guid.NewGuid();
        var dataModel = new PrincipalDataModel
        {
            Id = principalId,
            Username = $"doc_{Guid.NewGuid():N}"[..20],
            PasswordHash = "hashed_pw",
            Name = "Custom Policy User",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            TenantId = tenantId,
            IsDeleted = false
        };
        dataModel.PrincipalPolicyAssignments.Add(new PrincipalPolicyAssignment
        {
            PrincipalId = principalId,
            ManagedPolicyId = policy.Id
        });

        identityDb.Principals.Add(dataModel);
        await identityDb.SaveChangesAsync();

        return principalId;
    }

    [Fact]
    public async Task TenantAdmin_DownloadsPrivatePdf_Returns200ViaDocumentsView()
    {
        var tenantId = Guid.NewGuid();
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");
        var doc = await SeedDocumentAsync(tenantId, "Admin Syllabus", "pdf", isPublic: false);

        var client = CreateActorClient(tenantId, adminId, nameof(AuthenticationMethod.Principal));
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var url = json.GetProperty("url").GetString()!;
        url.Should().Contain(".pdf");
        url.Should().NotContain(".webp");
        Uri.UnescapeDataString(url).Should().Contain("application/pdf");
    }

    [Fact]
    public async Task PrincipalWithOnlyContentRead_PrivatePdf_Returns403()
    {
        var tenantId = Guid.NewGuid();
        var userId = await SeedPrincipalWithActionsAsync(tenantId, "content:read");
        var doc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var client = CreateActorClient(tenantId, userId, nameof(AuthenticationMethod.Principal));
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PrincipalWithOnlyDocumentsView_PrivatePdf_Returns200()
    {
        var tenantId = Guid.NewGuid();
        var userId = await SeedPrincipalWithActionsAsync(tenantId, "documents:View");
        var doc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var client = CreateActorClient(tenantId, userId, nameof(AuthenticationMethod.Principal));
        var response = await client.GetAsync($"/documents/{doc.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CrossTenantCaller_PrivatePdf_ReturnsMasked404()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var adminA = await SeedPrincipalWithManagedPolicyAsync(tenantA, "TenantAdminAccess");
        var docB = await SeedDocumentAsync(tenantB, "Tenant B Private PDF", "pdf", isPublic: false);

        var client = CreateActorClient(tenantA, adminA, nameof(AuthenticationMethod.Principal));
        var response = await client.GetAsync($"/documents/{docB.Id}/download-url");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Staff_ListDocuments_ReturnsStatusIsPublicTypeAndPublicUrl()
    {
        var tenantId = Guid.NewGuid();
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");
        var publicDoc = await SeedDocumentAsync(tenantId, "Public Image", "png", isPublic: true);
        var privateDoc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var client = CreateActorClient(tenantId, adminId, nameof(AuthenticationMethod.Principal));
        var response = await client.GetAsync("/api/documents");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = await response.Content.ReadFromJsonAsync<JsonElement>();
        items.GetArrayLength().Should().BeGreaterThanOrEqualTo(2);

        var pubItem = items.EnumerateArray().First(x => x.GetProperty("id").GetGuid() == publicDoc.Id);
        pubItem.GetProperty("status").GetString().Should().Be("Pending");
        pubItem.GetProperty("isPublic").GetBoolean().Should().BeTrue();
        pubItem.GetProperty("type").GetString().Should().Be("Image");
        pubItem.GetProperty("publicUrl").GetString().Should().Be($"https://public-cdn.test.local/{publicDoc.S3Key}");

        var privItem = items.EnumerateArray().First(x => x.GetProperty("id").GetGuid() == privateDoc.Id);
        privItem.GetProperty("status").GetString().Should().Be("Pending");
        privItem.GetProperty("isPublic").GetBoolean().Should().BeFalse();
        privItem.GetProperty("type").GetString().Should().Be("Pdf");
        privItem.GetProperty("publicUrl").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task SuspendedTenant_BlocksMinimalApiDocumentsAndPrivateDownload_ButAllowsPublicDownload()
    {
        var tenantId = Guid.NewGuid();
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");
        var publicDoc = await SeedDocumentAsync(tenantId, "Public Image", "png", isPublic: true);
        var privateDoc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var guard = (AllowAllTenantLifecycleGuard)_factory.Services.GetRequiredService<ITenantLifecycleGuard>();
        guard.Overrides[tenantId] = TenantLifecycleErrors.Suspended;
        try
        {
            var client = CreateActorClient(tenantId, adminId, nameof(AuthenticationMethod.Principal));

            (await client.GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync($"/api/documents/{privateDoc.Id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync($"/documents/{privateDoc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var anonClient = _factory.CreateClient();
            (await anonClient.GetAsync($"/documents/{publicDoc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            guard.Overrides.TryRemove(tenantId, out _);
        }
    }

    [Fact]
    public async Task DeactivatedTenant_Returns404OnMinimalApiDocumentsAndPrivateDownload_ButAllowsPublicDownload()
    {
        var tenantId = Guid.NewGuid();
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");
        var publicDoc = await SeedDocumentAsync(tenantId, "Public Image", "png", isPublic: true);
        var privateDoc = await SeedDocumentAsync(tenantId, "Private PDF", "pdf", isPublic: false);

        var guard = (AllowAllTenantLifecycleGuard)_factory.Services.GetRequiredService<ITenantLifecycleGuard>();
        guard.Overrides[tenantId] = TenantLifecycleErrors.NotFound;
        try
        {
            var client = CreateActorClient(tenantId, adminId, nameof(AuthenticationMethod.Principal));

            (await client.GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"/api/documents/{privateDoc.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"/documents/{privateDoc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var anonClient = _factory.CreateClient();
            (await anonClient.GetAsync($"/documents/{publicDoc.Id}/download-url")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            guard.Overrides.TryRemove(tenantId, out _);
        }
    }

    [Fact]
    public async Task DocumentExistsQuery_ReturnsAuthoritativeIsPublicFlag()
    {
        var tenantId = Guid.NewGuid();
        var publicDoc = await SeedDocumentAsync(tenantId, "Public Syllabus", "pdf", isPublic: true);
        var privateDoc = await SeedDocumentAsync(tenantId, "Private Notes", "pdf", isPublic: false);

        using var scope = _factory.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        var client = bus.CreateRequestClient<DocumentExistsQuery>(TimeSpan.FromSeconds(10));

        var pubResp = await client.GetResponse<DocumentExistsResponse>(new DocumentExistsQuery(publicDoc.Id, tenantId));
        pubResp.Message.Exists.Should().BeTrue();
        pubResp.Message.IsPublic.Should().BeTrue();

        var privResp = await client.GetResponse<DocumentExistsResponse>(new DocumentExistsQuery(privateDoc.Id, tenantId));
        privResp.Message.Exists.Should().BeTrue();
        privResp.Message.IsPublic.Should().BeFalse();
    }

    [Fact]
    public async Task GetCourseDocumentDeliveryRequest_ReturnsOutputPrivateUrlWithTtlAndVariant_ForPrivateDoc()
    {
        var tenantId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var variantKey = $"documents/{tenantId}/{docId}/preview.pdf";
        using (var seedScope = _factory.Services.CreateScope())
        {
            HeaderTenantProvider.FallbackTenantId = tenantId;
            var db = seedScope.ServiceProvider.GetRequiredService<DocumentsDbContext>();
            var doc = Document.Create(docId, tenantId, "Guide", "Desc", "pdf",
                $"documents/{tenantId}/{docId}/source.pdf", 2048, null, isPublic: false, DateTime.UtcNow).Value;
            doc.ProcessingCompleted($"{{\"Variants\": {{\"preview\": \"{variantKey}\"}}}}", DateTime.UtcNow);
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
        }

        using var scope = _factory.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        var client = bus.CreateRequestClient<GetCourseDocumentDeliveryRequest>(TimeSpan.FromSeconds(10));

        var before = DateTimeOffset.UtcNow;
        var resp = await client.GetResponse<GetCourseDocumentDeliveryResponse>(
            new GetCourseDocumentDeliveryRequest(tenantId, docId, "preview", 600));
        var msg = resp.Message;

        msg.Found.Should().BeTrue();
        msg.IsPublic.Should().BeFalse();
        msg.ErrorCode.Should().BeNull();
        msg.FileName.Should().Be("Guide-preview.pdf");
        msg.ContentType.Should().Be("application/pdf");
        msg.FileSizeBytes.Should().Be(2048);
        msg.DownloadUrl.Should().Contain("r2.test.local").And.Contain("test-private-bucket").And.Contain(variantKey);
        msg.ExpiresAt.Should().NotBeNull();
        msg.ExpiresAt!.Value.Should().BeCloseTo(before.AddSeconds(600), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GetCourseDocumentDeliveryRequest_ReturnsPublicCdnUrlWithoutExpiry_ForPublicDoc()
    {
        var tenantId = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Cover", "png", isPublic: true);

        using var scope = _factory.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        var client = bus.CreateRequestClient<GetCourseDocumentDeliveryRequest>(TimeSpan.FromSeconds(10));

        var resp = await client.GetResponse<GetCourseDocumentDeliveryResponse>(
            new GetCourseDocumentDeliveryRequest(tenantId, doc.Id, null, 600));
        var msg = resp.Message;

        msg.Found.Should().BeTrue();
        msg.IsPublic.Should().BeTrue();
        msg.ErrorCode.Should().BeNull();
        msg.FileName.Should().Be("Cover.png");
        msg.ContentType.Should().Be("image/png");
        msg.FileSizeBytes.Should().Be(1024);
        msg.DownloadUrl.Should().Be($"https://public-cdn.test.local/{doc.S3Key}");
        msg.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task GetCourseDocumentDeliveryRequest_FailsClosed_OnCrossTenantMissingOrInvalidTtl()
    {
        var tenantId = Guid.NewGuid();
        var doc = await SeedDocumentAsync(tenantId, "Private", "pdf", isPublic: false);

        using var scope = _factory.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();
        var client = bus.CreateRequestClient<GetCourseDocumentDeliveryRequest>(TimeSpan.FromSeconds(10));

        var crossTenant = await client.GetResponse<GetCourseDocumentDeliveryResponse>(
            new GetCourseDocumentDeliveryRequest(Guid.NewGuid(), doc.Id, null, 600));
        crossTenant.Message.Found.Should().BeFalse();
        crossTenant.Message.DownloadUrl.Should().BeNull();
        crossTenant.Message.ErrorCode.Should().Be("Document.NotFound");

        var invalidTtl = await client.GetResponse<GetCourseDocumentDeliveryResponse>(
            new GetCourseDocumentDeliveryRequest(tenantId, doc.Id, null, 0));
        invalidTtl.Message.Found.Should().BeTrue();
        invalidTtl.Message.DownloadUrl.Should().BeNull();
        invalidTtl.Message.ErrorCode.Should().Be("Document.InvalidTtl");
    }
}
