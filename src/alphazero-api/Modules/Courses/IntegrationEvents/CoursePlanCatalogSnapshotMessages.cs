namespace AlphaZero.Modules.Courses.IntegrationEvents;

public sealed record CoursePlanCatalogSnapshotItem(
    Guid TenantId,
    Guid CourseId,
    Guid CoursePlanId,
    string TargetResourceArn,
    string Title,
    CoursePlanAvailability Availability,
    long SourceVersion);

/// <summary>
/// Read-only cross-module query contract so Payments can verify its Products mirror
/// against Courses source availability without querying Courses tables directly.
/// </summary>
public sealed record GetCoursePlanCatalogSnapshotsRequest(
    IReadOnlyCollection<Guid>? TenantIds = null,
    IReadOnlyCollection<Guid>? CoursePlanIds = null);

public sealed record GetCoursePlanCatalogSnapshotsResponse(
    bool Succeeded,
    IReadOnlyList<CoursePlanCatalogSnapshotItem> Items,
    string? ErrorCode = null);
