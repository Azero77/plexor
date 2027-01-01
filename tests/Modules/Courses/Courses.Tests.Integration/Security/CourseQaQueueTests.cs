using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Courses.Application.Courses.Queries.ListCourses;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Courses.Presentation.Courses.AddSection;
using AlphaZero.Modules.Courses.Presentation.Courses.Create;
using AlphaZero.Modules.Courses.Presentation.Courses.Get;
using AlphaZero.Modules.Courses.Presentation.Courses.Items;
using AlphaZero.Modules.Courses.Presentation.Courses.State;
using AlphaZero.Modules.Courses.Presentation.Subjects.Create;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using Courses.Tests.Integration.Abstractions;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Courses.Tests.Integration.Security;

public class CapturingPolicyEvaluatorService : IPolicyEvaluatorService
{
    public ErrorOr<Success> ResultToReturn { get; set; } = ErrorOr.Result.Success;
    public List<AuthorizationContext> CapturedContexts { get; } = [];

    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
    {
        CapturedContexts.Add(context);
        return Task.FromResult(ResultToReturn);
    }

    public void Reset()
    {
        ResultToReturn = ErrorOr.Result.Success;
        CapturedContexts.Clear();
    }
}

[Collection("Integration")]
public class CourseQaQueueSecurityApiFactory : ApiFactory
{
    public CapturingPolicyEvaluatorService Evaluator { get; } = new();

    protected override bool OwnsDatabase => false;

    public void UseSharedDatabase(ApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddSingleton<IPolicyEvaluatorService>(Evaluator);
        });
    }
}

[Collection("Integration")]
public class CourseQaQueueTests : IClassFixture<CourseQaQueueSecurityApiFactory>, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly CourseQaQueueSecurityApiFactory _factory;
    private readonly HttpClient _client;

    public CourseQaQueueTests(CourseQaQueueSecurityApiFactory factory, ApiFactory primaryFactory)
    {
        _factory = factory;
        _factory.UseSharedDatabase(primaryFactory);
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        _factory.Evaluator.Reset();
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
    }

    private void SetContext(Guid tenantId, Guid? userId = null)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        if (userId.HasValue)
            _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.Value.ToString());
    }

    private async Task<Guid> SeedCourseWithItemAsync(Guid tenantId, Guid creatorId, string title)
    {
        SetContext(tenantId, creatorId);

        var subjectResp = await _client.PostAsJsonAsync("/courses/subjects", new CreateSubjectRequest { Name = "QA Subject" });
        subjectResp.EnsureSuccessStatusCode();
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<CreateSubjectResponse>())!.Id;

        var courseResp = await _client.PostAsJsonAsync("/courses", new CreateCourseRequest { Title = title, SubjectId = subjectId });
        courseResp.EnsureSuccessStatusCode();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<CreateCourseResponse>())!.Id;

        var sectionResp = await _client.PostAsJsonAsync($"/courses/{courseId}/sections", new AddSectionRequest { Title = "Section 1" });
        sectionResp.EnsureSuccessStatusCode();

        var course = await _client.GetFromJsonAsync<CourseResponse>($"/courses/{courseId}");
        var sectionId = course!.Sections.First().Id;

        using var articleContent = JsonDocument.Parse("""{"type":"doc","content":[]}""");
        var itemResp = await _client.PostAsJsonAsync($"/courses/{courseId}/sections/{sectionId}/items", new
        {
            CourseId = courseId,
            SectionId = sectionId,
            Title = "Lesson 1",
            MainType = "Article",
            Content = articleContent.RootElement
        });
        itemResp.EnsureSuccessStatusCode();

        return courseId;
    }

    [Fact]
    public async Task ListCourses_Should_AuthorizeAgainstCanonicalServiceRootArn()
    {
        var tenantId = Guid.NewGuid();
        SetContext(tenantId, Guid.NewGuid());
        _factory.Evaluator.Reset();

        var response = await _client.GetAsync("/courses");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _factory.Evaluator.CapturedContexts.Should().ContainSingle(c =>
            c.RequiredPermission == "courses:View" &&
            c.ResourceType == "course" &&
            c.ResourceTenantId == tenantId.ToString() &&
            c.ResourcePath == "root");
    }

    [Fact]
    public async Task ListCourses_Should_Return403_WhenPolicyDenies()
    {
        var tenantId = Guid.NewGuid();
        SetContext(tenantId, Guid.NewGuid());
        _factory.Evaluator.ResultToReturn = Error.Forbidden("Access.Denied", "Denied");

        var response = await _client.GetAsync("/courses");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("InvalidStatus")]
    [InlineData("0")]
    public async Task ListCourses_Should_Return400_WhenStatusFilterIsInvalid(string status)
    {
        var tenantId = Guid.NewGuid();
        SetContext(tenantId, Guid.NewGuid());

        var response = await _client.GetAsync($"/courses?status={Uri.EscapeDataString(status)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task QaReviewFlow_Should_FilterQueue_PersistAndClearRejection_AndEmitOutboxEvents()
    {
        var tenantId = Guid.NewGuid();
        var submitterId = Guid.NewGuid();
        var managerId = Guid.NewGuid();
        const string title = "QA Physics Course";
        const string reason = "Missing worked examples";

        var bus = _factory.Services.GetRequiredService<IBus>();
        using var observer = RecordingPublishObserver.ConnectOnce(bus);

        var courseId = await SeedCourseWithItemAsync(tenantId, submitterId, title);

        // Submit for review
        SetContext(tenantId, submitterId);
        var submitResp = await _client.PatchAsJsonAsync($"/courses/{courseId}/review", new { });
        submitResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Review queue filter (case-insensitive)
        SetContext(tenantId, managerId);
        var underReview = await _client.GetFromJsonAsync<PagedResult<CourseSummaryDto>>("/courses?status=underreview");
        underReview!.Items.Should().ContainSingle(c => c.Id == courseId && c.Status == "UnderReview");

        var draftBeforeReject = await _client.GetFromJsonAsync<PagedResult<CourseSummaryDto>>("/courses?status=Draft");
        draftBeforeReject!.Items.Should().NotContain(c => c.Id == courseId);

        // Reject with feedback
        var rejectResp = await _client.PatchAsJsonAsync($"/courses/{courseId}/reject", new RejectCourseRequest
        {
            CourseId = courseId,
            Reason = reason
        });
        rejectResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify persisted feedback on GET /courses and GET /courses/{Id}
        var draftAfterReject = await _client.GetFromJsonAsync<PagedResult<CourseSummaryDto>>("/courses?status=Draft");
        draftAfterReject!.Items.Should().ContainSingle(c =>
            c.Id == courseId &&
            c.Status == "Draft" &&
            c.RejectionReason == reason &&
            c.RejectedOn != null);

        var getAfterReject = await _client.GetFromJsonAsync<CourseResponse>($"/courses/{courseId}");
        getAfterReject!.Status.Should().Be("Draft");
        getAfterReject.RejectionReason.Should().Be(reason);
        getAfterReject.RejectedOn.Should().NotBeNull();

        // Resubmit clears rejection feedback
        SetContext(tenantId, submitterId);
        var resubmitResp = await _client.PatchAsJsonAsync($"/courses/{courseId}/review", new { });
        resubmitResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getAfterResubmit = await _client.GetFromJsonAsync<CourseResponse>($"/courses/{courseId}");
        getAfterResubmit!.Status.Should().Be("UnderReview");
        getAfterResubmit.RejectionReason.Should().BeNull();
        getAfterResubmit.RejectedOn.Should().BeNull();

        // Approve emits integration event
        SetContext(tenantId, managerId);
        var approveResp = await _client.PatchAsJsonAsync($"/courses/{courseId}/approve", new { });
        approveResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify both CourseRejectedIntegrationEvent and CourseApprovedIntegrationEvent were published via module bus / outbox
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            var current = RecordingPublishObserver.Messages.ToList();
            if (current.OfType<CourseRejectedIntegrationEvent>().Any(e => e.CourseId == courseId) &&
                current.OfType<CourseApprovedIntegrationEvent>().Any(e => e.CourseId == courseId))
                break;
            await Task.Delay(100);
        }

        var publishedMessages = RecordingPublishObserver.Messages.ToList();

        publishedMessages.OfType<CourseRejectedIntegrationEvent>().Should().ContainSingle(e =>
            e.TenantId == tenantId &&
            e.CourseId == courseId &&
            e.CourseTitle == title &&
            e.SubmitterId == submitterId &&
            e.RejectionReason == reason &&
            e.EventId != Guid.Empty);

        publishedMessages.OfType<CourseApprovedIntegrationEvent>().Should().ContainSingle(e =>
            e.TenantId == tenantId &&
            e.CourseId == courseId &&
            e.CourseTitle == title &&
            e.SubmitterId == submitterId &&
            e.EventId != Guid.Empty);
    }
}
