namespace AlphaZero.Shared.Authorization;

public enum PermissionScope
{
    Tenant,
    Platform
}

public sealed record PermissionDefinition(
    string Name,
    PermissionScope Scope,
    string Description = "",
    bool IsDeferred = false);

public static class Permissions
{
    public static class Courses
    {
        public static readonly PermissionDefinition Create = new("courses:Create", PermissionScope.Tenant, "Initialize a new course in Draft status.");
        public static readonly PermissionDefinition View = new("courses:View", PermissionScope.Tenant, "View course structure and content.");
        public static readonly PermissionDefinition Edit = new("courses:Edit", PermissionScope.Tenant, "Add/reorder sections, lessons, and quizzes; rename/archive/soft-delete courses and sections.");
        public static readonly PermissionDefinition Submit = new("courses:Submit", PermissionScope.Tenant, "Submit a course for QA review.");
        public static readonly PermissionDefinition Approve = new("courses:Approve", PermissionScope.Tenant, "Perform final QA and mark as Approved.");
        public static readonly PermissionDefinition Reject = new("courses:Reject", PermissionScope.Tenant, "Send course back to worker with feedback.");
        public static readonly PermissionDefinition Publish = new("courses:Publish", PermissionScope.Tenant, "Make course visible to all students in the tenant.");
        public static readonly PermissionDefinition Enroll = new("courses:Enroll", PermissionScope.Tenant, "Join a course via code or payment.");
        public static readonly PermissionDefinition ViewAnalytics = new("courses:ViewAnalytics", PermissionScope.Tenant, "View course and tenant course analytics.");
        public static readonly PermissionDefinition OverviewManage = new("courses.overview:Manage", PermissionScope.Tenant, "Manage course overview metadata.");
    }

    public static class Enrollments
    {
        public static readonly PermissionDefinition List = new("enrollments:List", PermissionScope.Tenant, "List enrollments for support/admin tooling.");
        public static readonly PermissionDefinition View = new("enrollments:View", PermissionScope.Tenant, "View enrollment details and audit logs.");
        public static readonly PermissionDefinition Complete = new("enrollments:Complete", PermissionScope.Tenant, "Mark curriculum items complete for an enrollment.");
        public static readonly PermissionDefinition Manage = new("enrollments:Manage", PermissionScope.Tenant, "Suspend, reactivate, or deactivate enrollments.");
    }

    public static class Subjects
    {
        public static readonly PermissionDefinition Create = new("subjects:Create", PermissionScope.Tenant, "Create new subject categories.");
        public static readonly PermissionDefinition List = new("subjects:List", PermissionScope.Tenant, "List all subjects in the tenant.");
        public static readonly PermissionDefinition View = new("subjects:View", PermissionScope.Tenant, "View specific subject details.");
        public static readonly PermissionDefinition Edit = new("subjects:Edit", PermissionScope.Tenant, "Rename and soft-delete subject categories.");
    }

    public static class Video
    {
        public static readonly PermissionDefinition Upload = new("video:Upload", PermissionScope.Tenant, "Upload raw MP4s to S3.");
        public static readonly PermissionDefinition Stream = new("video:Stream", PermissionScope.Tenant, "Access HLS/Dash streaming segments.");
        public static readonly PermissionDefinition Edit = new("video:Edit", PermissionScope.Tenant, "Update video title or metadata.");
        public static readonly PermissionDefinition Delete = new("video:Delete", PermissionScope.Tenant, "Permanently remove video assets.");
        public static readonly PermissionDefinition List = new("video:List", PermissionScope.Tenant, "List videos in the tenant.");
        public static readonly PermissionDefinition View = new("video:View", PermissionScope.Tenant, "View video details and processing state.");
    }

    public static class Documents
    {
        public static readonly PermissionDefinition Upload = new("documents:Upload", PermissionScope.Tenant, "Upload documents to storage.");
        public static readonly PermissionDefinition View = new("documents:View", PermissionScope.Tenant, "List and view documents.");
        public static readonly PermissionDefinition Delete = new("documents:Delete", PermissionScope.Tenant, "Delete document assets.");
    }

    public static class Content
    {
        public static readonly PermissionDefinition Read = new("content:read", PermissionScope.Tenant, "Read protected private document/content assets.");
    }

    public static class Assessments
    {
        public static readonly PermissionDefinition Create = new("assessments:Create", PermissionScope.Tenant, "Create draft assessments.");
        public static readonly PermissionDefinition Edit = new("assessments:Edit", PermissionScope.Tenant, "Edit draft or published assessments and content.");
        public static readonly PermissionDefinition View = new("assessments:View", PermissionScope.Tenant, "Staff read access to assessments.");
        public static readonly PermissionDefinition Publish = new("assessments:Publish", PermissionScope.Tenant, "Publish an assessment for student submissions.");
        public static readonly PermissionDefinition Archive = new("assessments:Archive", PermissionScope.Tenant, "Archive an assessment.");
        public static readonly PermissionDefinition Submit = new("assessments:Submit", PermissionScope.Tenant, "Start and submit student assessment attempts.");
        public static readonly PermissionDefinition ViewSubmissions = new("assessments:ViewSubmissions", PermissionScope.Tenant, "View student assessment submissions.");
    }

    public static class Identity
    {
        public static readonly PermissionDefinition ManagePolicies = new("identity:ManagePolicies", PermissionScope.Platform, "Create or delete managed policies.");
        public static readonly PermissionDefinition ManagePrincipals = new("identity:ManagePrincipals", PermissionScope.Tenant, "Create IAM principals and attach policies within caller scope.");
        public static readonly PermissionDefinition AssignRoles = new("identity:AssignRoles", PermissionScope.Tenant, "Assign roles to TenantUsers (deferred/unused in MVP per ADR-0017 D1.2).", IsDeferred: true);
    }

    public static class Library
    {
        public static readonly PermissionDefinition GenerateCodes = new("library:GenerateCodes", PermissionScope.Tenant, "Mint access codes for courses.");
        public static readonly PermissionDefinition SellCodes = new("library:SellCodes", PermissionScope.Tenant, "Search and record physical point-of-sale access code sales.");
        public static readonly PermissionDefinition ManageInventory = new("library:ManageInventory", PermissionScope.Tenant, "Distribute or void access codes and batches.");
        public static readonly PermissionDefinition Audit = new("library:Audit", PermissionScope.Tenant, "View financial and inventory logs.");
        public static readonly PermissionDefinition AttachCourses = new("library:AttachCourses", PermissionScope.Tenant, "Map courses to specific libraries.");
    }

    public static class Tenants
    {
        public static readonly PermissionDefinition Manage = new("tenants:Manage", PermissionScope.Platform, "Create, update, suspend, activate, or deactivate academies.");
        public static readonly PermissionDefinition List = new("tenants:List", PermissionScope.Platform, "List academies across the platform.");
        public static readonly PermissionDefinition View = new("tenants:View", PermissionScope.Tenant, "View academy details.");
    }

    public static class Payments
    {
        public static readonly PermissionDefinition ManageCatalog = new("payments:ManageCatalog", PermissionScope.Tenant, "Create or archive immutable Prices for Products owned by the actor's tenant.");
        public static readonly PermissionDefinition ManageAcademySettings = new("payments:ManageAcademySettings", PermissionScope.Platform, "Enable online selling and set Commission Share/refund-window policy for an Academy.");
        public static readonly PermissionDefinition ManageProviders = new("payments:ManageProviders", PermissionScope.Platform, "Configure Provider Accounts and currency routes.");
        public static readonly PermissionDefinition ViewAnalytics = new("payments:ViewAnalytics", PermissionScope.Tenant, "View one tenant's provider-account/currency analytics and transaction detail.");
        public static readonly PermissionDefinition ViewPlatformAnalytics = new("payments:ViewPlatformAnalytics", PermissionScope.Platform, "View all Academies while preserving provider-account/currency partitions.");
        public static readonly PermissionDefinition IssueRefund = new("payments:IssueRefund", PermissionScope.Platform, "Decide Refund Requests and issue provider-supported partial/full Refunds.");
        public static readonly PermissionDefinition OpenReview = new("payments:OpenReview", PermissionScope.Platform, "Open an evidence-backed Payment Review Case.");
        public static readonly PermissionDefinition ApproveReview = new("payments:ApproveReview", PermissionScope.Platform, "Approve or reject a Payment Review Case (maker != checker).");
        public static readonly PermissionDefinition RecordSettlement = new("payments:RecordSettlement", PermissionScope.Platform, "Resolve an approved Settlement case after confirmed transfer evidence.");
        public static readonly PermissionDefinition AdjustLedger = new("payments:AdjustLedger", PermissionScope.Platform, "Resolve an approved manual-adjustment case through the Ledger posting path.");
        public static readonly PermissionDefinition RunReconciliation = new("payments:RunReconciliation", PermissionScope.Platform, "Run/re-drive reconciliation and inspect persisted findings.");
    }
}

public static class PermissionRegistry
{
    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        // Courses
        Permissions.Courses.Create,
        Permissions.Courses.View,
        Permissions.Courses.Edit,
        Permissions.Courses.Submit,
        Permissions.Courses.Approve,
        Permissions.Courses.Reject,
        Permissions.Courses.Publish,
        Permissions.Courses.Enroll,
        Permissions.Courses.ViewAnalytics,
        Permissions.Courses.OverviewManage,

        // Enrollments
        Permissions.Enrollments.List,
        Permissions.Enrollments.View,
        Permissions.Enrollments.Complete,
        Permissions.Enrollments.Manage,

        // Subjects
        Permissions.Subjects.Create,
        Permissions.Subjects.List,
        Permissions.Subjects.View,
        Permissions.Subjects.Edit,

        // Video
        Permissions.Video.Upload,
        Permissions.Video.Stream,
        Permissions.Video.Edit,
        Permissions.Video.Delete,
        Permissions.Video.List,
        Permissions.Video.View,

        // Documents
        Permissions.Documents.Upload,
        Permissions.Documents.View,
        Permissions.Documents.Delete,

        // Content
        Permissions.Content.Read,

        // Assessments
        Permissions.Assessments.Create,
        Permissions.Assessments.Edit,
        Permissions.Assessments.View,
        Permissions.Assessments.Publish,
        Permissions.Assessments.Archive,
        Permissions.Assessments.Submit,
        Permissions.Assessments.ViewSubmissions,

        // Identity
        Permissions.Identity.ManagePolicies,
        Permissions.Identity.ManagePrincipals,
        Permissions.Identity.AssignRoles,

        // Library
        Permissions.Library.GenerateCodes,
        Permissions.Library.SellCodes,
        Permissions.Library.ManageInventory,
        Permissions.Library.Audit,
        Permissions.Library.AttachCourses,

        // Tenants
        Permissions.Tenants.Manage,
        Permissions.Tenants.List,
        Permissions.Tenants.View,

        // Payments
        Permissions.Payments.ManageCatalog,
        Permissions.Payments.ManageAcademySettings,
        Permissions.Payments.ManageProviders,
        Permissions.Payments.ViewAnalytics,
        Permissions.Payments.ViewPlatformAnalytics,
        Permissions.Payments.IssueRefund,
        Permissions.Payments.OpenReview,
        Permissions.Payments.ApproveReview,
        Permissions.Payments.RecordSettlement,
        Permissions.Payments.AdjustLedger,
        Permissions.Payments.RunReconciliation
    ];

    private static readonly Dictionary<string, PermissionDefinition> ByName =
        All.ToDictionary(p => p.Name, StringComparer.Ordinal);

    public static bool IsRegistered(string action) => ByName.ContainsKey(action);

    public static bool TryGet(string action, out PermissionDefinition definition) =>
        ByName.TryGetValue(action, out definition!);
}
