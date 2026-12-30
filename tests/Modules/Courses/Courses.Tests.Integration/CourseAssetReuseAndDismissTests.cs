using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Presentation.Courses.AddSection;
using AlphaZero.Modules.Courses.Presentation.Courses.Create;
using AlphaZero.Modules.Courses.Presentation.Courses.Get;
using AlphaZero.Modules.Courses.Presentation.Courses.Pool;
using AlphaZero.Modules.Courses.Presentation.Subjects.Create;
using AlphaZero.Shared.Domain;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Courses.Tests.Integration;

public class CourseAssetReuseAndDismissTests : BaseIntegrationTest
{
    public CourseAssetReuseAndDismissTests(ApiFactory factory) : base(factory)
    {
    }

    private async Task<(Guid CourseId, Guid SectionId)> SeedCourseWithSection(Guid tenantId, Guid subjectId, string title)
    {
        SetTenant(tenantId);
        var courseResp = await Client.PostAsJsonAsync("/courses", new CreateCourseRequest { Title = title, Description = title, SubjectId = subjectId });
        courseResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var courseId = (await courseResp.Content.ReadFromJsonAsync<CreateCourseResponse>())!.Id;

        await Client.PostAsJsonAsync($"/courses/{courseId}/sections", new AddSectionRequest { Title = "Section 1" });
        var course = await Client.GetFromJsonAsync<CourseResponse>($"/courses/{courseId}");
        return (courseId, course!.Sections.Single().Id);
    }

    private async Task<Guid> SeedSubject(Guid tenantId)
    {
        SetTenant(tenantId);
        var resp = await Client.PostAsJsonAsync("/courses/subjects", new CreateSubjectRequest { Name = "Physics", Description = "Physics" });
        return (await resp.Content.ReadFromJsonAsync<CreateSubjectResponse>())!.Id;
    }

    [Fact]
    public async Task SameResourceArn_CanBeReusedAcrossCourses_AndDismissOnlyArchivesOwnCourseRow()
    {
        var tenantId = Guid.NewGuid();
        var subjectId = await SeedSubject(tenantId);
        var (courseA, sectionA) = await SeedCourseWithSection(tenantId, subjectId, "Course A");
        var (courseB, sectionB) = await SeedCourseWithSection(tenantId, subjectId, "Course B");

        var sharedArn = ResourceArn.ForVideo(tenantId, Guid.NewGuid());
        var assetA = VideoCourseAsset.Create(Guid.NewGuid(), tenantId, sharedArn, "Shared Video", courseA).Value;
        assetA.MarkAvailable();
        var assetB = VideoCourseAsset.Create(Guid.NewGuid(), tenantId, sharedArn, "Shared Video", courseB).Value;
        assetB.MarkAvailable();

        DbContext.CourseAssets.AddRange(assetA, assetB);
        await DbContext.SaveChangesAsync();

        // Cross-course attach of Course A's asset into Course B must fail with 403 CourseAsset.WrongCourse
        SetTenant(tenantId);
        var wrongCourseResp = await Client.PostAsJsonAsync(
            $"/courses/{courseB}/pool/{assetA.Id}/assign",
            new AssignAssetRequest { CourseId = courseB, AssetId = assetA.Id, SectionId = sectionB, Title = "Wrong" });
        wrongCourseResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrongCourseResp.Content.ReadAsStringAsync()).Should().Contain("CourseAsset.WrongCourse");

        // Attaching Course B's own row works
        var assignBResp = await Client.PostAsJsonAsync(
            $"/courses/{courseB}/pool/{assetB.Id}/assign",
            new AssignAssetRequest { CourseId = courseB, AssetId = assetB.Id, SectionId = sectionB, Title = "Valid B" });
        assignBResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Dismissing Course A's unused row archives ONLY Course A's row; Course B remains Available
        var dismissResp = await Client.DeleteAsync($"/courses/{courseA}/pool/{assetA.Id}/dismiss");
        dismissResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rows = await ExecuteDbContextAsync(db =>
            db.CourseAssets.AsNoTracking().Where(a => a.Id == assetA.Id || a.Id == assetB.Id).ToListAsync());
        rows.Single(r => r.Id == assetA.Id).State.Should().Be(CourseAssetState.Archived);
        rows.Single(r => r.Id == assetB.Id).State.Should().Be(CourseAssetState.Available);

        // Silence unused variable warning while keeping sectionA in fixture
        sectionA.Should().NotBeEmpty();
    }
}
