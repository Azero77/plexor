using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Presentation.Courses.Create;
using AlphaZero.Modules.Courses.Presentation.Courses.Pool;
using AlphaZero.Modules.Courses.Presentation.Subjects.Create;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using AlphaZero.Shared.Domain;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Courses.Tests.Integration;

public class CourseAssetPoolRegistrationTests : BaseIntegrationTest
{
    public CourseAssetPoolRegistrationTests(ApiFactory factory) : base(factory)
    {
    }

    private async Task<Guid> SeedCourse(Guid tenantId, string title)
    {
        SetTenant(tenantId);
        var subjectResp = await Client.PostAsJsonAsync("/courses/subjects", new CreateSubjectRequest { Name = $"Subj-{Guid.NewGuid():N}", Description = "Desc" });
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<CreateSubjectResponse>())!.Id;
        var courseResp = await Client.PostAsJsonAsync("/courses", new CreateCourseRequest { Title = title, Description = title, SubjectId = subjectId });
        courseResp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await courseResp.Content.ReadFromJsonAsync<CreateCourseResponse>())!.Id;
    }

    [Fact]
    public async Task AsyncEvents_RegisterVideoDocumentAndAssessmentPoolAssets_IdempotentlyWithFreshGuids()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await SeedCourse(tenantId, "Course Async");
        var courseArn = ResourceArn.ForCourse(tenantId, courseId).Value;

        var videoId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var assessmentId = Guid.NewGuid();

        using var scope = Factory.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        await bus.Publish(new UploadVideoRequestedEvent(videoId, tenantId, DateTime.UtcNow, "None", true, courseArn));
        await bus.Publish(new UploadVideoRequestedEvent(videoId, tenantId, DateTime.UtcNow, "None", true, courseArn)); // duplicate
        await bus.Publish(new DocumentUploadInitiatedEvent(docId, tenantId, "Guide", "guide.pdf", "application/pdf", 2048, courseArn));
        await bus.Publish(new AssessmentCreatedIntegrationEvent(assessmentId, tenantId, "Midterm", courseArn));
        await bus.Publish(new AssessmentCreatedIntegrationEvent(Guid.NewGuid(), tenantId, "Ignored", ResourceArn.ForPrincipal(tenantId, Guid.NewGuid()).Value));

        List<CourseAsset> assets = [];
        for (var i = 0; i < 50; i++)
        {
            assets = await ExecuteDbContextAsync(db =>
                db.CourseAssets.AsNoTracking().IgnoreQueryFilters().Where(a => a.TenantId == tenantId && a.CourseId == courseId).ToListAsync());
            if (assets.Count == 3) break;
            await Task.Delay(100);
        }

        assets.Should().HaveCount(3);
        assets.Single(a => a.CourseAssetType == CourseAssetType.Video).Id.Should().NotBe(videoId);
        assets.Single(a => a.CourseAssetType == CourseAssetType.Document).State.Should().Be(CourseAssetState.Pending);
        assets.Single(a => a.CourseAssetType == CourseAssetType.Assessment).Title.Should().Be("Midterm");
    }

    [Fact]
    public async Task RegisterPoolEndpoint_RejectsCrossTenantArn_WithForbidden()
    {
        var tenantId = Guid.NewGuid();
        var courseId = await SeedCourse(tenantId, "Course Pool Auth");
        var foreignArn = ResourceArn.ForVideo(Guid.NewGuid(), Guid.NewGuid()).Value;

        SetTenant(tenantId);
        var resp = await Client.PostAsJsonAsync(
            $"/courses/{courseId}/pool",
            new RegisterPoolAssetRequest { CourseId = courseId, ResourceArn = foreignArn });

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
