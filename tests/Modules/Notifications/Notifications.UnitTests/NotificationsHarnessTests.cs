using System.Net;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Identity.IntegrationEvents;
using AlphaZero.Modules.Notifications;
using AlphaZero.Modules.Notifications.Consumers;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlphaZero.Modules.Notifications.UnitTests;

public class NotificationsHarnessTests
{
    private const string FakeApiKey = "re_test_super_secret_key_do_not_log_12345";

    [Fact]
    public async Task NotificationDispatcher_FansOutToAllRegisteredChannels()
    {
        var channelA = new RecordingChannel("email");
        var channelB = new RecordingChannel("fcm-push");
        var logger = new CapturingLogger<NotificationDispatcher>();
        var dispatcher = new NotificationDispatcher([channelA, channelB], logger);

        var msg = new NotificationMessage(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "student@example.com",
            "Subject",
            "<p>Body</p>",
            "Body",
            TenantBranding.PlatformDefault,
            "TestEvent");

        await dispatcher.DispatchAsync(msg);

        channelA.Received.Should().ContainSingle().Which.EventId.Should().Be(msg.EventId);
        channelB.Received.Should().ContainSingle().Which.EventId.Should().Be(msg.EventId);
    }

    [Fact]
    public void NotificationsModule_RegisterGlobal_RegistersOnlyEmailNotificationChannel()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var module = new NotificationsModule();
        module.RegisterGlobal(services);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var channels = scope.ServiceProvider.GetServices<INotificationChannel>().ToList();

        channels.Should().ContainSingle()
            .Which.Should().BeOfType<EmailNotificationChannel>();
    }

    [Fact]
    public async Task AssessmentGradingCompleted_ResolvesCachedKeycloakEmail_AndSendsWithIdempotencyKey()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        const string globalUserId = "kc-user-42";
        var resendHandler = new RecordingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"email_123"}""", Encoding.UTF8, "application/json")
            });
        var keycloakHandler = new RecordingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                return JsonResponse(new { access_token = "kc-token", expires_in = 300 });
            }

            return JsonResponse(new { email = "student@academy.test" });
        });

        await using var provider = BuildHarnessProvider(
            tenantId,
            studentId,
            globalUserId,
            isLocalPrincipal: false,
            tenantBranding: new TenantBrandingResponse(tenantId, true, "Syria Academy", "https://cdn.test/logo.png", "#0F766E"),
            resendHandler,
            keycloakHandler);

        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        var firstEventId = Guid.NewGuid();
        await harness.Bus.Publish(new AssessmentGradingCompletedIntegrationEvent(
            firstEventId, tenantId, Guid.NewGuid(), Guid.NewGuid(), studentId, 87.5m, true));

        (await harness.Consumed.Any<AssessmentGradingCompletedIntegrationEvent>()).Should().BeTrue();
        (await harness.GetConsumerHarness<AssessmentGradingCompletedConsumer>()
            .Consumed.Any<AssessmentGradingCompletedIntegrationEvent>()).Should().BeTrue();

        var secondEventId = Guid.NewGuid();
        await harness.Bus.Publish(new AssessmentGradingCompletedIntegrationEvent(
            secondEventId, tenantId, Guid.NewGuid(), Guid.NewGuid(), studentId, 42m, false));

        await WaitUntilAsync(() => resendHandler.Requests.Count == 2);

        // Verify Keycloak user endpoint hit only once due to short-TTL cache
        keycloakHandler.Requests.Count(r => r.Uri.AbsolutePath.Contains($"/users/{globalUserId}", StringComparison.Ordinal))
            .Should().Be(1);

        resendHandler.Requests.Should().HaveCount(2);
        var firstReq = resendHandler.Requests[0];
        firstReq.IdempotencyKey.Should().Be(firstEventId.ToString());
        firstReq.Body.Should().Contain("student@academy.test");
        firstReq.Body.Should().Contain("Passed");
        firstReq.Body.Should().Contain("87.5");
        firstReq.Body.Should().Contain("Syria Academy");
        firstReq.Body.Should().Contain("#0F766E");
        firstReq.Body.Should().Contain("https://cdn.test/logo.png");

        var secondReq = resendHandler.Requests[1];
        secondReq.IdempotencyKey.Should().Be(secondEventId.ToString());
        secondReq.Body.Should().Contain("Not Passed");
        secondReq.Body.Should().Contain("42");
    }

    [Fact]
    public async Task CourseApproved_WithValidSubmitterEmail_DispatchesBrandedEmail()
    {
        var tenantId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var resendHandler = new RecordingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent("""{"id":"ok"}""") });
        var keycloakHandler = new RecordingHttpMessageHandler(_ =>
            JsonResponse(new { email = "worker@academy.test" }));

        await using var provider = BuildHarnessProvider(
            tenantId,
            submitterId,
            "kc-worker-1",
            isLocalPrincipal: false,
            tenantBranding: new TenantBrandingResponse(tenantId, true, "Alpha Academy", null, "#1D4ED8"),
            resendHandler,
            keycloakHandler);

        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        var eventId = Guid.NewGuid();
        await harness.Bus.Publish(new CourseApprovedIntegrationEvent(
            eventId, tenantId, Guid.NewGuid(), "Physics 101", submitterId, DateTime.UtcNow));

        (await harness.GetConsumerHarness<CourseApprovedConsumer>()
            .Consumed.Any<CourseApprovedIntegrationEvent>()).Should().BeTrue();
        await WaitUntilAsync(() => resendHandler.Requests.Count == 1);

        resendHandler.Requests[0].IdempotencyKey.Should().Be(eventId.ToString());
        resendHandler.Requests[0].Body.Should().Contain("worker@academy.test");
        resendHandler.Requests[0].Body.Should().Contain("Physics 101");
        resendHandler.Requests[0].Body.Should().Contain("Alpha Academy");
    }

    [Fact]
    public async Task CourseApproved_AndRejected_ForLocalPrincipalWithoutEmail_SkipGracefullyWithWarningLog()
    {
        var tenantId = Guid.NewGuid();
        var localPrincipalId = Guid.NewGuid();
        var resendHandler = new RecordingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK));
        var keycloakHandler = new RecordingHttpMessageHandler(_ =>
            throw new InvalidOperationException("Keycloak must not be called for local PrincipalType.User"));

        var resolverLogger = new CapturingLogger<RecipientEmailResolver>();

        await using var provider = BuildHarnessProvider(
            tenantId,
            localPrincipalId,
            globalUserId: null,
            isLocalPrincipal: true,
            tenantBranding: new TenantBrandingResponse(tenantId, false, string.Empty, null, string.Empty),
            resendHandler,
            keycloakHandler,
            resolverLogger);

        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        await harness.Bus.Publish(new CourseApprovedIntegrationEvent(
            Guid.NewGuid(), tenantId, Guid.NewGuid(), "Local Course", localPrincipalId, DateTime.UtcNow));
        await harness.Bus.Publish(new CourseRejectedIntegrationEvent(
            Guid.NewGuid(), tenantId, Guid.NewGuid(), "Local Course", localPrincipalId, "Needs fixes", DateTime.UtcNow));

        (await harness.GetConsumerHarness<CourseApprovedConsumer>()
            .Consumed.Any<CourseApprovedIntegrationEvent>()).Should().BeTrue();
        (await harness.GetConsumerHarness<CourseRejectedConsumer>()
            .Consumed.Any<CourseRejectedIntegrationEvent>()).Should().BeTrue();

        resendHandler.Requests.Should().BeEmpty();
        resolverLogger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Local PrincipalType.User", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CourseRejected_IncludesPersistedRejectionReason_HtmlEncoded_AndFallsBackToPlatformBranding()
    {
        var tenantId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var resendHandler = new RecordingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent("""{"id":"ok"}""") });
        var keycloakHandler = new RecordingHttpMessageHandler(_ =>
            JsonResponse(new { email = "owner@academy.test" }));

        await using var provider = BuildHarnessProvider(
            tenantId,
            submitterId,
            "kc-owner-9",
            isLocalPrincipal: false,
            tenantBranding: null, // Simulate lookup miss -> platform fallback
            resendHandler,
            keycloakHandler);

        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        var eventId = Guid.NewGuid();
        await harness.Bus.Publish(new CourseRejectedIntegrationEvent(
            eventId,
            tenantId,
            Guid.NewGuid(),
            "Chemistry 201",
            submitterId,
            "Missing syllabus <script>alert(1)</script>",
            DateTime.UtcNow));

        (await harness.GetConsumerHarness<CourseRejectedConsumer>()
            .Consumed.Any<CourseRejectedIntegrationEvent>()).Should().BeTrue();
        await WaitUntilAsync(() => resendHandler.Requests.Count == 1);

        var body = resendHandler.Requests[0].Body;
        resendHandler.Requests[0].IdempotencyKey.Should().Be(eventId.ToString());
        body.Should().Contain("Missing syllabus");
        body.Should().NotContain("<script>alert(1)</script>");
        body.Should().Contain(TenantBranding.PlatformDefault.Name);
        body.Should().Contain(TenantBranding.PlatformDefault.PrimaryColor);
    }

    [Fact]
    public async Task ResendEmailSender_NeverLogsApiKeyOrFullBody_AndThrowsOnFailureForRetry()
    {
        var logger = new CapturingLogger<ResendEmailSender>();
        const string sensitiveBody = "CONFIDENTIAL_QUIZ_FEEDBACK_BODY_TOKEN_999";
        var handler = new RecordingHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError));

        using var httpClient = new HttpClient(handler);
        var sender = new ResendEmailSender(
            httpClient,
            Options.Create(new EmailSettings { ResendApiKey = FakeApiKey }),
            logger);

        var message = new EmailMessage(
            Guid.NewGuid(),
            "student@example.com",
            "Quiz graded",
            $"<p>{sensitiveBody}</p>",
            sensitiveBody,
            "Academy");

        var act = () => sender.SendAsync(message);
        await act.Should().ThrowAsync<HttpRequestException>();

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].AuthorizationScheme.Should().Be("Bearer");
        handler.Requests[0].IdempotencyKey.Should().Be(message.IdempotencyKey.ToString());

        var allLogs = string.Join("\n", logger.Entries.Select(e => e.Message));
        allLogs.Should().NotContain(FakeApiKey);
        allLogs.Should().NotContain(sensitiveBody);
    }

    [Fact]
    public void RetryPolicy_MatchesExponentialBackoff_5s_30s_2m()
    {
        NotificationRetryPolicy.Intervals.Should().Equal(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(2));
    }

    private static ServiceProvider BuildHarnessProvider(
        Guid tenantId,
        Guid userId,
        string? globalUserId,
        bool isLocalPrincipal,
        TenantBrandingResponse? tenantBranding,
        RecordingHttpMessageHandler resendHandler,
        RecordingHttpMessageHandler keycloakHandler,
        CapturingLogger<RecipientEmailResolver>? resolverLogger = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();

        services.Configure<EmailSettings>(o =>
        {
            o.ResendApiKey = FakeApiKey;
            o.BaseUrl = "https://api.resend.test";
            o.FromAddress = "noreply@alphazero.test";
        });
        services.Configure<KeycloakAdminSettings>(o =>
        {
            o.AdminBaseUrl = "https://kc.test";
            o.Realm = "alpha-zero";
            o.CacheTtlSeconds = 300;
        });

        services.AddSingleton<IEmailSender>(sp => new ResendEmailSender(
            new HttpClient(resendHandler),
            sp.GetRequiredService<IOptions<EmailSettings>>(),
            sp.GetRequiredService<ILogger<ResendEmailSender>>()));

        services.AddSingleton<IKeycloakUserEmailLookup>(sp => new KeycloakUserEmailLookup(
            new HttpClient(keycloakHandler),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<IOptions<KeycloakAdminSettings>>(),
            sp.GetRequiredService<ILogger<KeycloakUserEmailLookup>>()));

        services.AddScoped<ITenantBrandingLookup, TenantBrandingLookup>();
        services.AddScoped<IRecipientEmailResolver>(sp => new RecipientEmailResolver(
            sp.GetRequiredService<IRequestClient<GetTenantUserIdentityRequest>>(),
            sp.GetRequiredService<IKeycloakUserEmailLookup>(),
            resolverLogger ?? sp.GetRequiredService<ILogger<RecipientEmailResolver>>()));
        services.AddScoped<INotificationChannel, EmailNotificationChannel>();
        services.AddScoped<INotificationDispatcher, NotificationDispatcher>();

        services.AddMassTransitTestHarness(x =>
        {
            x.AddConsumer<AssessmentGradingCompletedConsumer, AssessmentGradingCompletedConsumerDefinition>();
            x.AddConsumer<CourseApprovedConsumer, CourseApprovedConsumerDefinition>();
            x.AddConsumer<CourseRejectedConsumer, CourseRejectedConsumerDefinition>();

            x.AddInlineConsumer<GetTenantUserIdentityRequest>(async ctx =>
            {
                await ctx.RespondAsync(new TenantUserIdentityResponse(
                    userId,
                    Exists: true,
                    GlobalUserId: globalUserId,
                    IsLocalPrincipal: isLocalPrincipal));
            });

            x.AddInlineConsumer<GetTenantBrandingRequest>(async ctx =>
            {
                await ctx.RespondAsync(tenantBranding ??
                    new TenantBrandingResponse(tenantId, false, string.Empty, null, string.Empty));
            });
        });

        return services.BuildServiceProvider(validateScopes: false);
    }

    private static HttpResponseMessage JsonResponse(object value) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent(JsonSerializer.Serialize(value))
        };

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private sealed class RecordingChannel(string name) : INotificationChannel
    {
        public string Name => name;
        public List<NotificationMessage> Received { get; } = [];

        public Task SendAsync(NotificationMessage message, CancellationToken cancellationToken = default)
        {
            Received.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed record RecordedHttpRequest(
        Uri Uri,
        string? AuthorizationScheme,
        string? IdempotencyKey,
        string Body);

    private sealed class RecordingHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<RecordedHttpRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;

            Requests.Add(new RecordedHttpRequest(
                request.RequestUri!,
                request.Headers.Authorization?.Scheme,
                idempotencyKey,
                body));

            return responder(request);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

internal static class MassTransitTestHarnessExtensions
{
    public static void AddInlineConsumer<TMessage>(
        this IBusRegistrationConfigurator configurator,
        Func<ConsumeContext<TMessage>, Task> handler)
        where TMessage : class
    {
        InlineConsumer<TMessage>.Handler = handler;
        configurator.AddConsumer<InlineConsumer<TMessage>>();
    }

    private sealed class InlineConsumer<TMessage> : IConsumer<TMessage>
        where TMessage : class
    {
        public static Func<ConsumeContext<TMessage>, Task>? Handler { get; set; }

        public Task Consume(ConsumeContext<TMessage> context) =>
            Handler is null ? Task.CompletedTask : Handler(context);
    }
}
