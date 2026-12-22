using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.CrossModule;

/// <summary>
/// Read-only cross-module adapter for MirrorVsCourses reconciliation.
/// Queries Courses over the in-memory MassTransit bus; Payments never joins Courses tables.
/// </summary>
public sealed class CourseCatalogSnapshotProvider(
    IBus moduleBus,
    ILogger<CourseCatalogSnapshotProvider> logger) : ICourseCatalogSnapshotProvider
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    public async Task<ErrorOr<IReadOnlyList<SourceCoursePlanSnapshot>>> GetCoursePlanSnapshotsAsync(
        IReadOnlyCollection<Guid>? tenantIds,
        IReadOnlyCollection<Guid>? coursePlanIds,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = moduleBus.CreateRequestClient<GetCoursePlanCatalogSnapshotsRequest>(RequestTimeout);
            var response = await client.GetResponse<GetCoursePlanCatalogSnapshotsResponse>(
                new GetCoursePlanCatalogSnapshotsRequest(tenantIds, coursePlanIds),
                cancellationToken);

            if (!response.Message.Succeeded)
            {
                return Error.Failure(
                    "Reconciliation.CoursesSnapshotFailed",
                    $"Courses returned error '{response.Message.ErrorCode ?? "unknown"}' while reading catalog snapshots.");
            }

            IReadOnlyList<SourceCoursePlanSnapshot> snapshots = response.Message.Items
                .Select(i => new SourceCoursePlanSnapshot(
                    i.TenantId,
                    i.CourseId,
                    i.CoursePlanId,
                    i.TargetResourceArn,
                    i.Availability == CoursePlanAvailability.Available ? "Available" : "Unavailable",
                    i.SourceVersion))
                .ToArray();

            return ErrorOrFactory.From(snapshots);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is RequestTimeoutException or RequestFaultException)
        {
            logger.LogWarning(ex, "Courses catalog snapshot lookup failed during MirrorVsCourses reconciliation.");
            return Error.Failure(
                "Reconciliation.CoursesSnapshotUnavailable",
                "Courses catalog snapshot query timed out or faulted.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Courses catalog snapshot lookup failed unexpectedly during MirrorVsCourses reconciliation.");
            return Error.Failure(
                "Reconciliation.CoursesSnapshotUnavailable",
                "Courses catalog snapshot query is unavailable.");
        }
    }
}
