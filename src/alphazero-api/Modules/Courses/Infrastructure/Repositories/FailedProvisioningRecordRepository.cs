using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Courses.Infrastructure.Repositories;

public class FailedProvisioningRecordRepository : IFailedProvisioningRecordRepository
{
    private readonly AppDbContext _context;

    public FailedProvisioningRecordRepository(AppDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(FailedProvisioningRecord record, CancellationToken cancellationToken = default)
    {
        await _context.FailedProvisioningRecords.AddAsync(record, cancellationToken);
    }

    public async Task<FailedProvisioningRecord?> GetBySourceAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        CancellationToken cancellationToken = default)
    {
        return await _context.FailedProvisioningRecords
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                r => r.TenantId == tenantId && r.SourceType == sourceType && r.SourceId == sourceId,
                cancellationToken);
    }

    public async Task ParkFailureAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        Guid userId,
        string targetResourceArn,
        string failureReason,
        CancellationToken cancellationToken = default)
    {
        if (_context.Database.IsRelational())
        {
            // One atomic upsert instead of check-then-insert: the unique (TenantId, SourceType,
            // SourceId) index makes concurrent redeliveries converge onto a single row while
            // counting this delivery as one more retry. Keep the literal in sync with the
            // HasConversion<string>() enum mapping.
            var now = DateTime.UtcNow;
            await _context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Courses"."FailedProvisioningRecords"
                    ("Id", "TenantId", "SourceType", "SourceId", "UserId", "TargetResourceArn", "FailureReason",
                     "Status", "RetryCount", "CreatedAt", "LastAttemptedAt")
                VALUES ({Guid.NewGuid()}, {tenantId}, {sourceType}, {sourceId}, {userId}, {targetResourceArn}, {failureReason},
                        'Failed', 1, {now}, {now})
                ON CONFLICT ("TenantId", "SourceType", "SourceId") DO UPDATE SET
                    "FailureReason" = EXCLUDED."FailureReason",
                    "RetryCount" = "FailedProvisioningRecords"."RetryCount" + 1,
                    "Status" = 'Failed',
                    "LastAttemptedAt" = EXCLUDED."LastAttemptedAt";
                """, cancellationToken);
            return;
        }

        // EF InMemory (unit tests) cannot execute raw SQL. Concurrency there is sequential, so
        // the check-then-insert race the upsert avoids is not exercisable.
        var existing = await GetBySourceAsync(tenantId, sourceType, sourceId, cancellationToken);

        if (existing != null)
        {
            existing.RecordRetryFailure(failureReason);
        }
        else
        {
            _context.FailedProvisioningRecords.Add(
                FailedProvisioningRecord.Create(tenantId, sourceType, sourceId, userId, targetResourceArn, failureReason));
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkProvisionedIfExistsAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetBySourceAsync(tenantId, sourceType, sourceId, cancellationToken);

        if (existing != null && existing.Status != ProvisioningStatus.Provisioned)
        {
            existing.MarkProvisioned();
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<FailedProvisioningRecord>> GetFailedRecordsAsync(CancellationToken cancellationToken = default)
    {
        return await _context.FailedProvisioningRecords
            .Where(r => r.Status == ProvisioningStatus.Failed)
            .OrderByDescending(r => r.LastAttemptedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FailedProvisioningRecord>> GetUnprovisionedByTenantAndAccessCodesAsync(
        Guid tenantId,
        IReadOnlyList<Guid> accessCodeIds,
        CancellationToken cancellationToken = default)
    {
        var ids = accessCodeIds.ToList();

        return await _context.FailedProvisioningRecords
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId
                        && r.SourceType == CourseAccessSourceType.AccessCode
                        && r.Status != ProvisioningStatus.Provisioned
                        && ids.Contains(r.SourceId))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        await _context.SaveChangesAsync(cancellationToken);
    }
}
