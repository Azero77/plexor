using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Identity.Tests.Integration.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Identity.Tests.Integration;

public class IdentitySeedingTests : BaseIntegrationTest
{
    private static readonly Guid StudentPrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TeacherPrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid SuperAdminPrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000003");

    private static readonly Guid StudentAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid TeacherAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid SuperAdminAccessPolicyId = Guid.Parse("00000000-0000-0000-0000-000000000005");

    public IdentitySeedingTests(ApiFactory factory) : base(factory)
    {
    }

    private async Task ClearIdentityTablesAsync()
    {
        DbContext.Principals.RemoveRange(await DbContext.Principals.Include(p => p.ManagedPolicies).ToListAsync());
        DbContext.ManagedPolicies.RemoveRange(await DbContext.ManagedPolicies.ToListAsync());
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task SeedAsync_WithIncludeDevUsersFalse_SeedsElevenRolesAndTwelvePoliciesAndOmitsSuperAdmin()
    {
        await ClearIdentityTablesAsync();
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);

        var principals = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .ToListAsync();
        var policies = await DbContext.ManagedPolicies.ToListAsync();

        principals.Should().HaveCount(11);
        principals.Should().OnlyContain(p => p.PrincipalType == PrincipalType.Role);
        principals.Should().NotContain(p => p.Id == SuperAdminPrincipalId || p.Name == "SuperAdmin");

        policies.Should().HaveCount(12);
        policies.Should().NotContain(p => p.Id == SuperAdminAccessPolicyId || p.Name == "SuperAdminAccess");
        policies.Should().Contain(p => p.Name == "PlatformFinanceAccess" && p.Classification == ManagedPolicyClassification.Platform);

        principals.Should().OnlyContain(p => p.ManagedPolicies.Count == 1);
        policies.SelectMany(p => p.Statements).Should().OnlyContain(s => s.Effect);
    }

    [Fact]
    public async Task SeedAsync_WithIncludeDevUsersTrue_SeedsTwelvePrincipalsAndThirteenPoliciesIncludingSuperAdmin()
    {
        await ClearIdentityTablesAsync();
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: true);

        var principals = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .ToListAsync();
        var policies = await DbContext.ManagedPolicies.ToListAsync();

        principals.Should().HaveCount(12);
        principals.Should().Contain(p => p.Id == SuperAdminPrincipalId && p.PrincipalType == PrincipalType.User);
        policies.Should().HaveCount(13);
        policies.Should().Contain(p => p.Id == SuperAdminAccessPolicyId && p.Name == "SuperAdminAccess");
        policies.Should().Contain(p => p.Name == "PlatformFinanceAccess" && p.Classification == ManagedPolicyClassification.Platform);
    }

    [Fact]
    public async Task SeedAsync_PreservesExistingSeededGuidsIncludingStudentAccess()
    {
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: true);

        var principals = await DbContext.Principals.ToDictionaryAsync(p => p.Name, p => p.Id);
        var policies = await DbContext.ManagedPolicies.ToDictionaryAsync(p => p.Name, p => p.Id);

        principals["Student"].Should().Be(StudentPrincipalId);
        principals["Teacher"].Should().Be(TeacherPrincipalId);
        principals["SuperAdmin"].Should().Be(SuperAdminPrincipalId);

        policies["StudentAccess"].Should().Be(StudentAccessPolicyId);
        policies["TeacherAccess"].Should().Be(TeacherAccessPolicyId);
        policies["SuperAdminAccess"].Should().Be(SuperAdminAccessPolicyId);

        var expectedNewRoles = new (string Role, string Policy, string GuidStr)[]
        {
            ("TenantsManager", "TenantsManagerAccess", "00000000-0000-0000-0000-000000000011"),
            ("TenantAdmin", "TenantAdminAccess", "00000000-0000-0000-0000-000000000012"),
            ("TenantCourseManager", "TenantCourseManagerAccess", "00000000-0000-0000-0000-000000000013"),
            ("CourseWorker", "CourseWorkerAccess", "00000000-0000-0000-0000-000000000014"),
            ("LibraryManager", "LibraryManagerAccess", "00000000-0000-0000-0000-000000000015"),
            ("LibraryAccountant", "LibraryAccountantAccess", "00000000-0000-0000-0000-000000000016"),
            ("LibraryWorker", "LibraryWorkerAccess", "00000000-0000-0000-0000-000000000017"),
            ("TenantSupport", "TenantSupportAccess", "00000000-0000-0000-0000-000000000018"),
            ("AppSupport", "AppSupportAccess", "00000000-0000-0000-0000-000000000019"),
        };

        foreach (var (role, policy, guidStr) in expectedNewRoles)
        {
            var expectedId = Guid.Parse(guidStr);
            principals[role].Should().Be(expectedId);
            policies[policy].Should().Be(expectedId);
        }
    }

    [Fact]
    public async Task SeedAsync_WhenRunTwice_IsIdempotent()
    {
        await ClearIdentityTablesAsync();
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);

        var principals = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .ToListAsync();
        var policies = await DbContext.ManagedPolicies.ToListAsync();

        principals.Should().HaveCount(11);
        policies.Should().HaveCount(12);
        principals.Should().OnlyContain(p => p.ManagedPolicies.Count == 1);
    }

    [Fact]
    public async Task SeedAsync_WhenLegacyTeacherAccessIsMutated_RepairsPolicyOnReseed()
    {
        await ClearIdentityTablesAsync();
        var legacyTeacherPolicy = new ManagedPolicy(
            TeacherAccessPolicyId,
            "TeacherAccessOld",
            [
                new ManagedPolicyStatement("AllowCourseReviewAndEdit", ["courses:View"], true),
                new ManagedPolicyStatement("AllowExamManagement", ["exams:Create", "exams:Grade", "exams:View"], false)
            ]);
        DbContext.ManagedPolicies.Add(legacyTeacherPolicy);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);
        DbContext.ChangeTracker.Clear();

        var repaired = await DbContext.ManagedPolicies.SingleAsync(p => p.Id == TeacherAccessPolicyId);
        repaired.Name.Should().Be("TeacherAccess");
        repaired.Statements.Should().OnlyContain(s => s.Effect);
        var allActions = repaired.Statements.SelectMany(s => s.Actions).ToList();
        allActions.Should().NotContain(a => a.StartsWith("exams:", StringComparison.OrdinalIgnoreCase));
        allActions.Should().Contain(["assessments:Create", "assessments:Edit", "assessments:ViewSubmissions"]);

        var teacher = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .SingleAsync(p => p.Id == TeacherPrincipalId);
        teacher.ManagedPolicies.Select(mp => mp.Id).Should().BeEquivalentTo([TeacherAccessPolicyId]);
    }

    [Fact]
    public async Task SeedAsync_WhenPrincipalManagedPolicyLinksDrift_SynchronizesLinksIdempotently()
    {
        await ClearIdentityTablesAsync();
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);

        var teacher = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .SingleAsync(p => p.Id == TeacherPrincipalId);
        teacher.ManagedPolicies.Clear();
        var studentPolicy = await DbContext.ManagedPolicies.SingleAsync(mp => mp.Id == StudentAccessPolicyId);
        teacher.ManagedPolicies.Add(studentPolicy);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);
        DbContext.ChangeTracker.Clear();

        var resyncedTeacher = await DbContext.Principals
            .Include(p => p.ManagedPolicies)
            .SingleAsync(p => p.Id == TeacherPrincipalId);
        resyncedTeacher.ManagedPolicies.Select(mp => mp.Id).Should().BeEquivalentTo([TeacherAccessPolicyId]);
    }

    [Fact]
    public async Task SeededPolicies_EnforceExpectedPermissionsForTenantsManagerTenantAdminAndTeacher()
    {
        await IdentitySeedReader.SeedAsync(DbContext, includeDevUsers: false);

        var engine = new PolicyEvaluationEngine(new ConditionEvaluatorService(null!, []));
        var tenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var tenantArn = ResourceArn.ForTenant(tenantId);
        var assessmentArn = ResourceArn.ForAssessment(tenantId, Guid.Parse("22222222-2222-2222-2222-222222222222"));

        async Task<bool> IsAllowed(string roleName, string permission, ResourceArn targetArn)
        {
            var principal = await DbContext.Principals
                .Include(p => p.ManagedPolicies)
                .SingleAsync(p => p.Name == roleName);

            var statements = principal.ManagedPolicies
                .SelectMany(mp => mp.GetPolicyStatements(ResourcePattern.All.Value, Guid.Empty).Value)
                .ToList();

            var context = new AuthorizationContext
            {
                AuthenticationMethod = "AccessToken",
                RequiredPermission = permission
            };

            var result = await engine.Evaluate(statements, context, targetArn);
            return !result.IsError;
        }

        (await IsAllowed("TenantsManager", "tenants:Manage", tenantArn)).Should().BeTrue();
        (await IsAllowed("TenantAdmin", "tenants:View", tenantArn)).Should().BeTrue();
        (await IsAllowed("TenantAdmin", "tenants:Manage", tenantArn)).Should().BeFalse();
        (await IsAllowed("Teacher", "assessments:Create", assessmentArn)).Should().BeTrue();
        (await IsAllowed("Teacher", "assessments:ViewSubmissions", assessmentArn)).Should().BeTrue();
    }
}
