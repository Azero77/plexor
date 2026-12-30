using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AlphaZero.API;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.VideoUploading.Domain.Models;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using FluentAssertions;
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
using VideoDbContext = AlphaZero.Modules.VideoUploading.Infrastructure.Persistance.AppDbContext;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace VideoUploading.Tests.Integration.Security;

public sealed class VideoSecurityApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _dbContainer = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("alphazero_videouploading_security_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public string ConnectionString => _dbContainer.GetConnectionString();

    private readonly Dictionary<string, string?> _previousEnvironment = new();

    public async Task InitializeAsync()
    {
        await _dbContainer.StartAsync();
        SetEnvironment("ASPNETCORE_ENVIRONMENT", "Development");
        SetEnvironment("DatabaseSettings__ConnectionString", ConnectionString);
        SetEnvironment("ConnectionStrings__alphazerodb", ConnectionString);
        SetEnvironment("Testing:BypassIAM", "false");
    }

    private void SetEnvironment(string name, string value)
    {
        _previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private void RestoreEnvironment()
    {
        foreach (var (name, value) in _previousEnvironment)
            Environment.SetEnvironmentVariable(name, value);
        _previousEnvironment.Clear();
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
                options.DefaultAuthenticateScheme = "RealIamTestScheme";
                options.DefaultChallengeScheme = "RealIamTestScheme";
            }).AddScheme<AuthenticationSchemeOptions, RealIamTestAuthHandler>("RealIamTestScheme", _ => { });

            services.AddAuthorizationBuilder()
                .SetDefaultPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder("RealIamTestScheme")
                    .RequireAuthenticatedUser()
                    .Build());

            services.RemoveAll<ITenantProvider>();
            services.AddHttpContextAccessor();
            services.AddScoped<ITenantProvider, HeaderTenantProvider>();

            // Non-Tenants integration tests use synthetic TenantIds without seeding Tenants rows.
            services.RemoveAll<AlphaZero.Shared.Authorization.ITenantLifecycleGuard>();
            services.AddSingleton<ConfigurableTenantLifecycleGuard>();
            services.AddSingleton<AlphaZero.Shared.Authorization.ITenantLifecycleGuard>(
                sp => sp.GetRequiredService<ConfigurableTenantLifecycleGuard>());

            services.AddSingleton(new Aspire.Shared.AWSResources
            {
                VideoCdnDomain = "cdn.test.local",
                VideoProgressQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue" },
                VideoFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-failed" },
                VideoPublishedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-pub" },
                DocumentUploadedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc" },
                DocumentProcessingCompletedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-completed" },
                DocumentProcessingFailedQueue = new Aspire.Shared.SQSQueueSettings { QueueUrl = "https://sqs.mock/mock-queue-doc-failed" }
            });
        });
    }

    public new async Task DisposeAsync()
    {
        await _dbContainer.StopAsync();
        RestoreEnvironment();
        await base.DisposeAsync();
    }
}

public sealed class HeaderTenantProvider(IHttpContextAccessor accessor) : ITenantProvider
{
    public Guid? GetTenant()
    {
        var ctx = accessor.HttpContext;
        if (ctx != null && ctx.Request.Headers.TryGetValue("X-TenantId", out var val) && Guid.TryParse(val, out var tid))
            return tid;
        return null;
    }
}

public sealed class RealIamTestAuthHandler(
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
            // No test user header → genuinely anonymous request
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
            new(CustomClaimTypes.Name, "Security Test Actor"),
            new(CustomClaimTypes.Username, $"actor-{userId:N}"),
            new(CustomClaimTypes.PrincipalType, "User"),
            new(CustomClaimTypes.IsManaged, "false"),
            new(CustomClaimTypes.IsGlobal, "false")
        };

        if (Context.Request.Headers.TryGetValue("X-TenantId", out var tenantStr))
            claims.Add(new(CustomClaimTypes.TenantId, tenantStr.ToString()));

        if (Context.Request.Headers.TryGetValue("X-Principal-Scope", out var scopeStr))
            claims.Add(new(CustomClaimTypes.PrincipalScope, scopeStr.ToString()));

        var identity = new ClaimsIdentity(claims, "RealIamTestScheme");
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "RealIamTestScheme")));
    }
}

public sealed class VideoSecurityIntegrationTests : IClassFixture<VideoSecurityApiFactory>
{
    private readonly VideoSecurityApiFactory _factory;

    public VideoSecurityIntegrationTests(VideoSecurityApiFactory factory)
    {
        _factory = factory;
    }

    private async Task<Guid> SeedPrincipalWithManagedPolicyAsync(Guid tenantId, string managedPolicyName)
    {
        using var scope = _factory.Services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var policy = await identityDb.ManagedPolicies
            .IgnoreQueryFilters()
            .FirstAsync(p => p.Name == managedPolicyName);

        var principalId = Guid.NewGuid();
        var dataModel = new PrincipalDataModel
        {
            Id = principalId,
            Username = $"user_{Guid.NewGuid():N}"[..20],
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

    private async Task<Guid> SeedVideoAsync(Guid tenantId, string encryptionMethod = "None")
    {
        using var scope = _factory.Services.CreateScope();
        var videoDb = scope.ServiceProvider.GetRequiredService<VideoDbContext>();

        var videoId = Guid.NewGuid();
        var metadata = new AlphaZero.Modules.VideoUploading.Domain.Models.VideoMetadata(
            originalFileName: "security.mp4",
            contentType: "video/mp4",
            fileSize: 2048,
            transcodingMethod: "FFMPEG",
            encryptionMethod: encryptionMethod);

        var video = Video.Create(videoId, tenantId, "Security Video", "Desc", metadata, DateTime.UtcNow).Value;
        videoDb.Videos.Add(video);
        await videoDb.SaveChangesAsync();
        return videoId;
    }

    private HttpClient CreateActorClient(Guid tenantId, Guid principalId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-User-Id", principalId.ToString());
        client.DefaultRequestHeaders.Add("X-Auth-Method", nameof(AuthenticationMethod.Principal));
        client.DefaultRequestHeaders.Add("X-Principal-Scope", $"az:*:{tenantId}:*");
        return client;
    }

    [Fact]
    public async Task StudentAccess_Receives403_OnAllDebugVideoRoutes()
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId);
        var studentId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "StudentAccess");
        var client = CreateActorClient(tenantId, studentId);

        (await client.GetAsync("/api/video-uploading/debug/videos")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}/state")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PatchAsJsonAsync($"/api/video-uploading/debug/videos/{videoId}", new { Title = "New", Description = "Desc" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/video-uploading/debug/videos/{videoId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TenantAdminAccess_CanReadListAndGet_ButReceives403_OnEditDeleteUpload()
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId);
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");
        var client = CreateActorClient(tenantId, adminId);

        (await client.GetAsync("/api/video-uploading/debug/videos")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // State may be 200 or 404 (no saga state row seeded), but MUST NOT be 403
        var stateStatus = (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}/state")).StatusCode;
        stateStatus.Should().NotBe(HttpStatusCode.Forbidden);
        stateStatus.Should().NotBe(HttpStatusCode.Unauthorized);

        (await client.PatchAsJsonAsync($"/api/video-uploading/debug/videos/{videoId}", new { Title = "Blocked", Description = "Desc" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.DeleteAsync($"/api/video-uploading/debug/videos/{videoId}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/video-uploading/upload", new
        {
            fileName = "test.mp4",
            contentType = "video/mp4",
            title = "Blocked Upload",
            targetResourceArn = ResourceArn.ForTenant(tenantId).ToString()
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TenantCourseManager_DeletesOwnVideo204_AndGets404OnCrossTenantVideo()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var ownVideoId = await SeedVideoAsync(tenantA);
        var otherVideoId = await SeedVideoAsync(tenantB);
        var managerId = await SeedPrincipalWithManagedPolicyAsync(tenantA, "TenantCourseManagerAccess");
        var client = CreateActorClient(tenantA, managerId);

        var deleteOwn = await client.DeleteAsync($"/api/video-uploading/debug/videos/{ownVideoId}");
        deleteOwn.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deleteOther = await client.DeleteAsync($"/api/video-uploading/debug/videos/{otherVideoId}");
        deleteOther.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetStreamingInfo_RejectsAnonymous_AllowsValidTicketAndReturnsActualEncryption()
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId, encryptionMethod: "None");

        var anonClient = _factory.CreateClient();
        anonClient.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        var anonResp = await anonClient.GetAsync($"/api/video/{videoId}");
        anonResp.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        var studentId = Guid.NewGuid();
        var deviceId = "device-fp-1";
        using var scope = _factory.Services.CreateScope();
        var signer = scope.ServiceProvider.GetRequiredService<IPlaybackTicketSigner>();
        var ticket = signer.GenerateTicket(
            tenantId, studentId, videoId, TimeSpan.FromMinutes(5), deviceId);

        var studentClient = CreateActorClient(tenantId, studentId);
        studentClient.DefaultRequestHeaders.Add("X-Device-Id", deviceId);
        var ticketResp = await studentClient.GetAsync($"/api/video/{videoId}?ticket={Uri.EscapeDataString(ticket)}");
        ticketResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ticketResp.Content.ReadFromJsonAsync<AlphaZero.Modules.VideoUploading.Application.Streaming.Queries.StreamingInfoResponseDTO>();
        body.Should().NotBeNull();
        body!.encryptionMethod.Should().Be("None");
        body.licenseUrl.Should().BeNull();
    }

    [Theory]
    [InlineData("TenantCourseManagerAccess", HttpStatusCode.OK)]
    [InlineData("TeacherAccess", HttpStatusCode.Forbidden)]
    [InlineData("TenantAdminAccess", HttpStatusCode.Forbidden)]
    [InlineData("CourseWorkerAccess", HttpStatusCode.Forbidden)]
    public async Task GetStreamingInfo_WithoutTicket_EnforcesSeededVideoStreamContract(string policyName, HttpStatusCode expected)
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId, encryptionMethod: "None");
        var actorId = await SeedPrincipalWithManagedPolicyAsync(tenantId, policyName);
        var client = CreateActorClient(tenantId, actorId);

        var resp = await client.GetAsync($"/api/video/{videoId}");
        resp.StatusCode.Should().Be(expected, $"policy={policyName}");
    }

    [Fact]
    public async Task SignalR_VideoProgressHub_RejectsAnonymousNegotiate()
    {
        var anonClient = _factory.CreateClient();
        var resp = await anonClient.PostAsync("/hubs/video-progress/negotiate?negotiateVersion=1", content: null);
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SuspendedTenant_BlocksVideoMinimalApiAndStreamingInfoWith403()
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId, encryptionMethod: "None");
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");

        var guard = _factory.Services.GetRequiredService<ConfigurableTenantLifecycleGuard>();
        guard.Overrides[tenantId] = TenantLifecycleErrors.Suspended;
        try
        {
            var client = CreateActorClient(tenantId, adminId);

            (await client.GetAsync("/api/video-uploading/debug/videos")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync($"/api/video/{videoId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            guard.Overrides.TryRemove(tenantId, out _);
        }
    }

    [Fact]
    public async Task DeactivatedTenant_BlocksVideoMinimalApiAndStreamingInfoWith404()
    {
        var tenantId = Guid.NewGuid();
        var videoId = await SeedVideoAsync(tenantId, encryptionMethod: "None");
        var adminId = await SeedPrincipalWithManagedPolicyAsync(tenantId, "TenantAdminAccess");

        var guard = _factory.Services.GetRequiredService<ConfigurableTenantLifecycleGuard>();
        guard.Overrides[tenantId] = TenantLifecycleErrors.NotFound;
        try
        {
            var client = CreateActorClient(tenantId, adminId);

            (await client.GetAsync("/api/video-uploading/debug/videos")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"/api/video-uploading/debug/videos/{videoId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync($"/api/video/{videoId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            guard.Overrides.TryRemove(tenantId, out _);
        }
    }
}

public sealed class ConfigurableTenantLifecycleGuard : ITenantLifecycleGuard
{
    public System.Collections.Concurrent.ConcurrentDictionary<Guid, ErrorOr.ErrorOr<ErrorOr.Success>> Overrides { get; } = new();

    public Task<ErrorOr.ErrorOr<ErrorOr.Success>> EnsureActiveAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(Overrides.TryGetValue(tenantId, out var result)
            ? result
            : ErrorOr.Result.Success);
}
