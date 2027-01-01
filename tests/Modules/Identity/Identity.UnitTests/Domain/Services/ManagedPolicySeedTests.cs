using System.Text.Json;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;
using FluentAssertions;

namespace Identity.UnitTests.Domain.Services;

public class ManagedPolicySeedTests
{
    private static Dictionary<string, ManagedPolicy> LoadSeedPoliciesByName()
    {
        var (_, managedPolicies) = IdentitySeedReader.GetData();
        return managedPolicies.ToDictionary(p => p.Name, StringComparer.Ordinal);
    }

    private static HashSet<string> GetActions(ManagedPolicy policy) =>
        policy.Statements
            .Where(s => s.Effect)
            .SelectMany(s => s.Actions)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void SeedData_ContainsAllThirteenManagedPoliciesWithExpectedClassification()
    {
        var policies = LoadSeedPoliciesByName();

        policies.Should().HaveCount(13);

        string[] platformPolicies =
        [
            "SuperAdminAccess",
            "TenantsManagerAccess",
            "PlatformFinanceAccess",
            "AppSupportAccess"
        ];

        string[] tenantAssignablePolicies =
        [
            "TenantAdminAccess",
            "TenantCourseManagerAccess",
            "TeacherAccess",
            "CourseWorkerAccess",
            "TenantSupportAccess",
            "LibraryManagerAccess",
            "LibraryAccountantAccess",
            "LibraryWorkerAccess",
            "StudentAccess"
        ];

        foreach (var name in platformPolicies)
        {
            policies.Should().ContainKey(name);
            policies[name].Classification.Should().Be(ManagedPolicyClassification.Platform, $"'{name}' must be classified as Platform");
        }

        foreach (var name in tenantAssignablePolicies)
        {
            policies.Should().ContainKey(name);
            policies[name].Classification.Should().Be(ManagedPolicyClassification.TenantAssignable, $"'{name}' must be classified as TenantAssignable");
        }
    }

    [Fact]
    public void PlatformPolicies_ContainExactExpectedPermissions()
    {
        var policies = LoadSeedPoliciesByName();

        GetActions(policies["SuperAdminAccess"]).Should().BeEquivalentTo(["*"]);

        GetActions(policies["TenantsManagerAccess"]).Should().BeEquivalentTo([
            "tenants:Manage",
            "tenants:View",
            "tenants:List",
            "payments:ManageAcademySettings"
        ]);

        GetActions(policies["PlatformFinanceAccess"]).Should().BeEquivalentTo([
            "payments:IssueRefund",
            "payments:OpenReview",
            "payments:ApproveReview",
            "payments:RecordSettlement",
            "payments:AdjustLedger",
            "payments:RunReconciliation",
            "payments:ViewPlatformAnalytics"
        ]);

        GetActions(policies["AppSupportAccess"]).Should().BeEquivalentTo([
            "tenants:View",
            "tenants:List",
            "courses:View",
            "subjects:List",
            "subjects:View"
        ]);
    }

    [Fact]
    public void TenantAssignablePolicies_EnforcePositiveAndNegativePermissionMatrix()
    {
        var policies = LoadSeedPoliciesByName();

        // LibraryWorkerAccess: SellCodes ONLY (no GenerateCodes, no ManageInventory)
        var libraryWorker = GetActions(policies["LibraryWorkerAccess"]);
        libraryWorker.Should().BeEquivalentTo(["library:SellCodes"]);
        libraryWorker.Should().NotContain(["library:GenerateCodes", "library:ManageInventory"]);

        // LibraryAccountantAccess: Audit + AttachCourses ONLY (no SellCodes)
        var libraryAccountant = GetActions(policies["LibraryAccountantAccess"]);
        libraryAccountant.Should().BeEquivalentTo(["library:Audit", "library:AttachCourses"]);
        libraryAccountant.Should().NotContain("library:SellCodes");

        // LibraryManagerAccess: library:* (covers library:ManageInventory)
        GetActions(policies["LibraryManagerAccess"]).Should().Contain("library:*");

        // CourseWorkerAccess: has enrollments:Manage + enrollments:Complete + assessments:View + video:Stream, lacks Publish/Archive
        var courseWorker = GetActions(policies["CourseWorkerAccess"]);
        courseWorker.Should().Contain(["enrollments:Manage", "enrollments:Complete", "assessments:View", "video:Stream"]);
        courseWorker.Should().NotContain(["assessments:Publish", "assessments:Archive"]);

        // TeacherAccess: has assessments:Publish/Archive/View + video:Stream/Upload + documents:Upload, lacks enrollments:Complete
        var teacher = GetActions(policies["TeacherAccess"]);
        teacher.Should().Contain(["assessments:Publish", "assessments:Archive", "assessments:View", "video:Stream", "video:Upload", "documents:Upload"]);
        teacher.Should().NotContain(["enrollments:Complete"]);

        // TenantCourseManagerAccess: has assessments:Publish/Archive/View + enrollments:Manage + enrollments:Complete
        GetActions(policies["TenantCourseManagerAccess"]).Should().Contain([
            "assessments:Publish",
            "assessments:Archive",
            "assessments:View",
            "enrollments:Manage",
            "enrollments:Complete"
        ]);

        // TenantAdminAccess: has payments:ViewAnalytics, video:List, video:View, content:read, enrollments:Manage, enrollments:Complete; stays without video:Stream
        var tenantAdmin = GetActions(policies["TenantAdminAccess"]);
        tenantAdmin.Should().Contain([
            "payments:ViewAnalytics",
            "video:List",
            "video:View",
            "content:read",
            "enrollments:Manage",
            "enrollments:Complete"
        ]);
        tenantAdmin.Should().NotContain("video:Stream");

        // TenantSupportAccess: has subjects:Create, subjects:Edit, enrollments:Manage, enrollments:Complete, identity:ManagePrincipals
        GetActions(policies["TenantSupportAccess"]).Should().Contain([
            "subjects:Create",
            "subjects:Edit",
            "enrollments:Manage",
            "enrollments:Complete",
            "identity:ManagePrincipals"
        ]);

        // StudentAccess: self-service only; lacks video:List/View/Stream, documents:View, content:read, blanket courses:View/enrollments:*
        var student = GetActions(policies["StudentAccess"]);
        student.Should().BeEquivalentTo([
            "courses:Enroll",
            "assessments:Submit",
            "subjects:List",
            "subjects:View"
        ]);
        student.Should().NotContain([
            "video:List",
            "video:View",
            "video:Stream",
            "documents:View",
            "content:read",
            "courses:View",
            "enrollments:*"
        ]);
    }

    [Fact]
    public void ManagedPolicyJsonOptions_RoundTripsConditionNodes()
    {
        var original = new ManagedPolicy(
            Guid.NewGuid(),
            "ConditionalPolicy",
            new List<ManagedPolicyStatement>
            {
                new(
                    "AllowIfOwner",
                    ["courses:View"],
                    true,
                    new AndNode(
                    [
                        new ConditionNode(
                            "principal.tenantId",
                            Operator.StringEquals,
                            JsonSerializer.SerializeToElement("tenant-1"))
                    ]))
            });

        var json = JsonSerializer.Serialize(new List<ManagedPolicy> { original }, IdentitySeedReader.ManagedPolicyJsonOptions);
        var roundTripped = JsonSerializer.Deserialize<List<ManagedPolicy>>(json, IdentitySeedReader.ManagedPolicyJsonOptions);

        roundTripped.Should().ContainSingle();
        var condition = roundTripped![0].Statements.Single().Condition.Should().BeOfType<AndNode>().Subject;
        var leaf = condition.Conditions.Should().ContainSingle().Which.Should().BeOfType<ConditionNode>().Subject;
        leaf.Property.Should().Be("principal.tenantId");
        leaf.Operator.Should().Be(Operator.StringEquals);
        leaf.Value.GetString().Should().Be("tenant-1");
    }
}
