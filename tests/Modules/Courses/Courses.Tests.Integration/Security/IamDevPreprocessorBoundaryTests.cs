using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Servies;
using AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions;
using AlphaZero.Modules.Assessments.Domain.Enums;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using AlphaZero.Shared.Authorization;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Courses.Tests.Integration.Security;

[Collection("Integration")]
public class IamDevPreprocessorApiFactory : ApiFactory
{
    protected override bool OwnsDatabase => false;

    public string SharedConnectionString { get; private set; } = string.Empty;

    public void UseSharedDatabase(ApiFactory primary)
    {
        SharedConnectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", SharedConnectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", SharedConnectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddScoped<IPolicyEvaluatorService, AlphaZero.Modules.Identity.Domain.Services.PolicyEvaluatorService>();
        });
    }
}

[Collection("Integration")]
public class IamDevPreprocessorBoundaryTests : IClassFixture<IamDevPreprocessorApiFactory>, IDisposable
{
    private readonly IamDevPreprocessorApiFactory _factory;
    private readonly HttpClient _client;

    public IamDevPreprocessorBoundaryTests(IamDevPreprocessorApiFactory factory, ApiFactory primaryFactory)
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

    private void ActAs(Guid tenantId, Guid userId, string authMethod)
    {
        TestTenantProvider.StaticTenantId = tenantId;
        _client.DefaultRequestHeaders.Remove("X-TenantId");
        _client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-User-Id");
        _client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        _client.DefaultRequestHeaders.Remove("X-Test-Auth-Method");
        _client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
    }

    [Fact]
    public async Task When_IAMDevPreprocessor_is_active_static_routes_bypass_secrets_stay_omitted_and_post_load_checks_enforce_403()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(_factory.SharedConnectionString);

        var tenantId = Guid.NewGuid();
        var ownerStudentId = Guid.NewGuid();
        var otherStudentId = Guid.NewGuid();
        var credentialSecret = $"cred-secret-{Guid.NewGuid():N}";
        var webhookSecret = $"hook-secret-{Guid.NewGuid():N}";

        await using (var conn = new NpgsqlConnection(_factory.SharedConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO "Payments"."ProviderAccounts"
                    ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES
                    (@id,'sham-cash','Test',@ext,'Active',@cred,@hook,@now);
                """;
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("ext", $"sc-dev-{Guid.NewGuid():N}");
            cmd.Parameters.AddWithValue("cred", credentialSecret);
            cmd.Parameters.AddWithValue("hook", webhookSecret);
            cmd.Parameters.AddWithValue("now", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync();
        }

        Guid enrollmentId;
        Guid submissionId;
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantProvider = scope.ServiceProvider.GetRequiredService<TestTenantProvider>();
            tenantProvider.CurrentTenantId = tenantId;

            var coursesDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var assessmentsDb = scope.ServiceProvider
                .GetRequiredService<AlphaZero.Modules.Assessments.Infrastructure.Persistance.AppDbContext>();
            await assessmentsDb.Database.MigrateAsync();

            var subject = AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject.Create(
                Guid.NewGuid(), tenantId, "DevBoundary", "Desc").Value;
            coursesDb.Subjects.Add(subject);

            var course = Course.Create(Guid.NewGuid(), tenantId, "Boundary Course", "Desc", subject.Id).Value;
            course.AddSection("Section 1");
            var section = course.Sections.First();
            using var doc = JsonDocument.Parse("""{"type":"doc","content":[]}""");
            var item = course.AddItem(section.Id, "Lesson 1", ResourceType.Article,
                [new ArticleCurriculumResource(Guid.NewGuid(), 0, doc.RootElement.Clone())]).Value;
            course.ActivateCurriculumBit(item.BitIndex);
            coursesDb.Courses.Add(course);

            var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, ownerStudentId, course.Id).Value;
            coursesDb.Enrollments.Add(enrollment);
            await coursesDb.SaveChangesAsync();
            enrollmentId = enrollment.Id;

            var assessment = Assessment.Create(
                Guid.NewGuid(), tenantId, "Quiz 1", "Desc", AlphaZero.Modules.Assessments.Domain.Enums.AssessmentType.MCQ, 50m).Value;
            var content = new AssessmentContent { Items = [] };
            assessment.UpdateContent(content, new AllowAllValidator()).IsError.Should().BeFalse();
            assessmentsDb.Assessments.Add(assessment);

            var submission = AssessmentSubmission.Create(
                Guid.NewGuid(), tenantId, assessment.Id, assessment.CurrentVersionId!.Value, ownerStudentId,
                course.Id, section.Id, item.Id, item.Resources.First().Id, assessment.PassingScore);
            assessmentsDb.Submissions.Add(submission);
            await assessmentsDb.SaveChangesAsync();
            submissionId = submission.Id;
        }

        ActAs(tenantId, otherStudentId, AuthenticationMethod.TenantUser.ToString());

        // 1. Static AccessControlAny route bypasses pre-handler evaluation cleanly under IAMDevPreprocessor,
        //    but MatchedPermission is never set so secret names stay omitted.
        var directoryResp = await _client.GetAsync("/payments/provider-accounts/directory");
        directoryResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var directoryBody = await directoryResp.Content.ReadAsStringAsync();
        directoryBody.Should().NotContain("credentialSecretName");
        directoryBody.Should().NotContain("webhookSecretName");
        directoryBody.Should().NotContain(credentialSecret);
        directoryBody.Should().NotContain(webhookSecret);

        // 2. Post-load query check (QueryAuthorizationBehavior + IQueryAuthorizer) still enforces real IAM -> 403.
        var submissionResp = await _client.GetAsync($"/assessments/submissions/{submissionId}");
        submissionResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Post-load command check (ResourceAuthorizationService) still enforces real IAM -> 403.
        var completeResp = await _client.PostAsJsonAsync(
            $"/courses/enrollments/{enrollmentId}/complete",
            new { enrollmentId, bitIndex = 0 });
        completeResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private sealed class AllowAllValidator : IAssestmentValidator
    {
        public AlphaZero.Modules.Assessments.Domain.Enums.AssessmentType AssessmentType => AlphaZero.Modules.Assessments.Domain.Enums.AssessmentType.MCQ;
        public ErrorOr.ErrorOr<ErrorOr.Success> Validate(AssessmentContent content) => ErrorOr.Result.Success;
    }
}
