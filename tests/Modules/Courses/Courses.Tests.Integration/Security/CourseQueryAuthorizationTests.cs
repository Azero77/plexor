using System.Net;
using System.Text.Json;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.ValueObjects;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using Autofac;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Courses.Tests.Integration.Security;

[Collection("Integration")]
public sealed class CourseQueryAuthorizationTests : IClassFixture<RealIamEnrollmentApiFactory>, IDisposable
{
    private readonly RealIamEnrollmentApiFactory _factory;
    private readonly HttpClient _client;

    public CourseQueryAuthorizationTests(RealIamEnrollmentApiFactory factory, ApiFactory primaryFactory)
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
        _client.DefaultRequestHeaders.Remove("X-Test-Anonymous");
    }

    private async Task<HttpResponseMessage> SendAnonymousAsync(string path, Guid tenantId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Test-Anonymous", "true");
        request.Headers.TryAddWithoutValidation("X-TenantId", tenantId.ToString());
        return await _client.SendAsync(request);
    }

    private void ActAs(Guid tenantId, Guid userId, string authMethod)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-Test-Anonymous");
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
    }

    private async Task<Guid> SeedCourseWithOverviewAsync(Guid tenantId, bool publish)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
        tenantProvider.CurrentTenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
            Guid.NewGuid(), tenantId, "Science", "Science").Value;
        db.Subjects.Add(subject);

        var course = Course.Create(Guid.NewGuid(), tenantId, publish ? "Published Course" : "Draft Course", "Desc", subject.Id).Value;
        if (publish)
        {
            course.AddSection("Section 1");
            var section = course.Sections.First();
            using var doc = JsonDocument.Parse("""{"type":"doc","content":[]}""");
            var article = new ArticleCurriculumResource(Guid.NewGuid(), 0, doc.RootElement.Clone());
            var item = course.AddItem(section.Id, "Item 1", ResourceType.Article, new[] { article });
            item.IsError.Should().BeFalse();
            course.ActivateCurriculumBit(item.Value.BitIndex);
            course.SubmitForReview().IsError.Should().BeFalse();
            course.Approve().IsError.Should().BeFalse();
            var plan = CoursePlan.Create(course.Id, "Default", Guid.NewGuid());
            course.AddPlan(plan.Name, plan.PrincipalId).IsError.Should().BeFalse();
            course.Publish().IsError.Should().BeFalse();
        }

        var overview = CourseOverview.Create(
            Guid.NewGuid(),
            tenantId,
            course.Id,
            RichText.Create("""{"type":"doc","content":[]}""").Value,
            null,
            null,
            null);

        db.Courses.Add(course);
        db.CourseOverviews.Add(overview);
        await db.SaveChangesAsync();
        return course.Id;
    }

    private async Task<Guid> SeedStaffWithActionsAsync(Guid tenantId, params string[] actions)
    {
        var principalId = Guid.NewGuid();
        var identityModule = _factory.Services.GetRequiredService<IdentityModule>();
        using var scope = identityModule.CreateScope();
        var identityDb = scope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();

        var policyId = Guid.NewGuid();
        var statement = ManagedPolicyStatement.Create("AllowTest", actions.ToList(), true).Value;
        identityDb.ManagedPolicies.Add(new ManagedPolicy(policyId, $"Test-{policyId:N}", [statement]));
        identityDb.Principals.Add(new PrincipalDataModel
        {
            Id = principalId,
            Username = $"staff-{principalId:N}",
            PasswordHash = "hashed",
            Name = "Course Staff",
            PrincipalType = PrincipalType.User,
            PrincipalScopePattern = $"az:*:{tenantId}:*",
            TenantId = tenantId,
            IsDeleted = false,
            InlinePolicies = [],
            PrincipalPolicyAssignments =
            [
                new() { PrincipalId = principalId, ManagedPolicyId = policyId }
            ]
        });
        await identityDb.SaveChangesAsync();
        return principalId;
    }

    [Fact]
    public async Task CourseView_And_Overview_EnforceAnonymousPublishedAndMaskDraftAndMissingAs404()
    {
        var tenantId = Guid.NewGuid();
        var publishedId = await SeedCourseWithOverviewAsync(tenantId, publish: true);
        var draftId = await SeedCourseWithOverviewAsync(tenantId, publish: false);
        var missingId = Guid.NewGuid();

        (await SendAnonymousAsync($"/courses/{publishedId}/view", tenantId)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAnonymousAsync($"/courses/{publishedId}/overview", tenantId)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendAnonymousAsync($"/courses/{draftId}/view", tenantId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAnonymousAsync($"/courses/{missingId}/view", tenantId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAnonymousAsync($"/courses/{draftId}/overview", tenantId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAnonymousAsync($"/courses/{missingId}/overview", tenantId)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        ActAs(tenantId, Guid.NewGuid(), nameof(AuthenticationMethod.TenantUser));
        (await _client.GetAsync($"/courses/{draftId}/view")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/courses/{missingId}/view")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/courses/{draftId}/overview")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.GetAsync($"/courses/{missingId}/overview")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var viewerId = await SeedStaffWithActionsAsync(tenantId, "courses:View");
        ActAs(tenantId, viewerId, nameof(AuthenticationMethod.Principal));
        (await _client.GetAsync($"/courses/{draftId}/view")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync($"/courses/{draftId}/overview")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var overviewManagerId = await SeedStaffWithActionsAsync(tenantId, "courses.overview:Manage");
        ActAs(tenantId, overviewManagerId, nameof(AuthenticationMethod.Principal));
        (await _client.GetAsync($"/courses/{draftId}/overview")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync($"/courses/{draftId}/view")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
