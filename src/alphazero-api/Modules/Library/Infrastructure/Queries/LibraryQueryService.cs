using System.Linq.Expressions;
using System.Text.Json;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;
using AlphaZero.Modules.Library.Application.Libraries.Queries.GetLibrary;
using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Modules.Library.Application.RedemptionAuditLogs.GetRedemptionLogs;
using AlphaZero.Modules.Library.Domain;
using AlphaZero.Modules.Library.Infrastructure.Persistance;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Library.Infrastructure.Queries;

public class LibraryQueryService : ILibraryQueryService
{
    private readonly AppDbContext _context;
    private readonly ITenantProvider _tenantProvider;

    public LibraryQueryService(AppDbContext context, ITenantProvider tenantProvider)
    {
        _context = context;
        _tenantProvider = tenantProvider;
    }

    public static readonly Expression<Func<AlphaZero.Modules.Library.Domain.Library, LibraryDto>> LibraryDtoProjection =
        l => new LibraryDto(
            l.Id,
            l.Name,
            l.Address,
            l.ContactNumber,
            l.AllowedResources.Select(r => r.Value).ToList());

    public static readonly Expression<Func<RedemptionAuditLog, RedemptionAuditLogDto>> RedemptionAuditLogDtoProjection =
        x => new RedemptionAuditLogDto(
            x.Id,
            x.AccessCodeId,
            x.LibraryId,
            x.RedeemedByUserId,
            x.StrategyId,
            x.TargetResourceArn.Value,
            x.RedeemedAt,
            x.IpAddress,
            x.DeviceFingerprint);

    public async Task<PagedResult<LibraryDto>> ListLibrariesAsync(int page, int perPage, CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return new PagedResult<LibraryDto>([], 0, page, perPage);

        var query = _context.Libraries
            .AsNoTracking()
            .Where(l => l.TenantId == tenantId.Value);

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderBy(l => l.Name)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(LibraryDtoProjection)
            .ToListAsync(cancellationToken);

        return new PagedResult<LibraryDto>(items, totalCount, page, perPage);
    }

    public async Task<LibraryDto?> GetLibraryByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return null;

        return await _context.Libraries
            .AsNoTracking()
            .Where(l => l.TenantId == tenantId.Value && l.Id == id)
            .Select(LibraryDtoProjection)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<PagedResult<RedemptionAuditLogDto>> GetRedemptionLogsAsync(
        Guid libraryId,
        DateOnly? from,
        DateOnly? to,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return new PagedResult<RedemptionAuditLogDto>([], 0, page, pageSize);

        var query = _context.RedemptionAuditLogs
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId.Value && x.LibraryId == libraryId);

        if (from.HasValue)
        {
            var fromDate = DateTime.SpecifyKind(from.Value.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            query = query.Where(x => x.RedeemedAt >= fromDate);
        }

        if (to.HasValue)
        {
            var toDate = DateTime.SpecifyKind(to.Value.ToDateTime(TimeOnly.MaxValue), DateTimeKind.Utc);
            query = query.Where(x => x.RedeemedAt <= toDate);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(x => x.RedeemedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(RedemptionAuditLogDtoProjection)
            .ToListAsync(cancellationToken);

        return new PagedResult<RedemptionAuditLogDto>(items, totalCount, page, pageSize);
    }

    public async Task<PagedResult<AccessCodeSummaryDto>> SearchAccessCodesAsync(
        Guid? libraryId,
        string? codeHash,
        Guid? batchId,
        AccessCodeStatus? status,
        int page,
        int perPage,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return new PagedResult<AccessCodeSummaryDto>([], 0, page, perPage);

        var query = _context.AccessCodes
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId.Value);

        if (libraryId.HasValue)
            query = query.Where(c => c.LibraryId == libraryId.Value);

        // Exact hash match only — never substring/LIKE/prefix search on secrets.
        if (!string.IsNullOrEmpty(codeHash))
            query = query.Where(c => c.CodeHash == codeHash);

        if (batchId.HasValue)
            query = query.Where(c => c.BatchId == batchId.Value);

        if (status.HasValue)
            query = query.Where(c => c.Status == status.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        if (totalCount == 0)
            return new PagedResult<AccessCodeSummaryDto>([], 0, page, perPage);

        var rows = await query
            .OrderByDescending(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(c => new
            {
                c.Id,
                c.BatchId,
                c.LibraryId,
                TargetResourceArn = c.TargetResourceArn.Value,
                c.Status,
                c.Metadata,
                c.RedeemedAt
            })
            .ToListAsync(cancellationToken);

        var codeIds = rows.Select(r => r.Id).ToList();

        var soldAtByCode = await _context.SaleRecords
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId.Value && codeIds.Contains(s.AccessCodeId))
            .GroupBy(s => s.AccessCodeId)
            .Select(g => new { AccessCodeId = g.Key, SoldAt = g.Max(s => s.SoldAt) })
            .ToDictionaryAsync(x => x.AccessCodeId, x => (DateTime?)x.SoldAt, cancellationToken);

        var voidedAtByCode = await _context.LibraryAuditLogs
            .AsNoTracking()
            .Where(l => l.TenantId == tenantId.Value && l.Action == "Voided" && codeIds.Contains(l.AggregateId))
            .GroupBy(l => l.AggregateId)
            .Select(g => new { AccessCodeId = g.Key, VoidedAt = g.Max(l => l.OccurredAt) })
            .ToDictionaryAsync(x => x.AccessCodeId, x => (DateTime?)x.VoidedAt, cancellationToken);

        var items = rows.Select(r =>
        {
            var (faceValue, currency) = ExtractPriceMetadata(r.Metadata);
            return new AccessCodeSummaryDto(
                r.Id,
                r.BatchId,
                r.LibraryId,
                r.TargetResourceArn,
                r.Status.ToString(),
                faceValue,
                currency,
                soldAtByCode.GetValueOrDefault(r.Id),
                r.RedeemedAt,
                voidedAtByCode.GetValueOrDefault(r.Id));
        }).ToList();

        return new PagedResult<AccessCodeSummaryDto>(items, totalCount, page, perPage);
    }

    public async Task<BatchStatusDto?> GetBatchStatusAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return null;

        var rows = await _context.AccessCodes
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId.Value && c.BatchId == batchId)
            .Select(c => new
            {
                c.LibraryId,
                TargetResourceArn = c.TargetResourceArn.Value,
                c.Status,
                c.CreatedAt
            })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
            return null;

        var first = rows[0];
        return new BatchStatusDto(
            BatchId: batchId,
            LibraryId: first.LibraryId,
            TargetResourceArn: first.TargetResourceArn,
            TotalCodes: rows.Count,
            Minted: rows.Count(r => r.Status == AccessCodeStatus.Minted),
            Distributed: rows.Count(r => r.Status == AccessCodeStatus.Distributed),
            Sold: rows.Count(r => r.Status == AccessCodeStatus.Sold),
            Redeemed: rows.Count(r => r.Status == AccessCodeStatus.Redeemed),
            Voided: rows.Count(r => r.Status == AccessCodeStatus.Voided),
            Expired: rows.Count(r => r.Status == AccessCodeStatus.Expired),
            CreatedAt: rows.Min(r => r.CreatedAt));
    }

    public async Task<PagedResult<LibraryAuditLogDto>> GetAuditLogsAsync(
        Guid? libraryId,
        string? action,
        DateOnly? from,
        DateOnly? to,
        int page,
        int perPage,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return new PagedResult<LibraryAuditLogDto>([], 0, page, perPage);

        var query = _context.LibraryAuditLogs
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId.Value);

        if (libraryId.HasValue)
            query = query.Where(x => x.LibraryId == libraryId.Value);

        if (!string.IsNullOrEmpty(action))
            query = query.Where(x => x.Action == action);

        if (from.HasValue)
        {
            var fromDate = DateTime.SpecifyKind(from.Value.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            query = query.Where(x => x.OccurredAt >= fromDate);
        }

        if (to.HasValue)
        {
            var toDate = DateTime.SpecifyKind(to.Value.ToDateTime(TimeOnly.MaxValue), DateTimeKind.Utc);
            query = query.Where(x => x.OccurredAt <= toDate);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var rows = await query
            .OrderByDescending(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .ToListAsync(cancellationToken);

        var items = rows.Select(x => new LibraryAuditLogDto(
            x.Id,
            x.EventId,
            x.AggregateId,
            x.LibraryId,
            x.ActorUserId,
            x.Action,
            x.Payload.RootElement.Clone(),
            x.OccurredAt)).ToList();

        return new PagedResult<LibraryAuditLogDto>(items, totalCount, page, perPage);
    }

    private static (decimal FaceValue, string Currency) ExtractPriceMetadata(JsonDocument? metadata)
    {
        decimal faceValue = 0m;
        string currency = "USD";

        if (metadata is null)
            return (faceValue, currency);

        if (metadata.RootElement.TryGetProperty("FaceValue", out var fvProp)
            && fvProp.ValueKind == JsonValueKind.Number
            && fvProp.TryGetDecimal(out var decVal))
        {
            faceValue = decVal;
        }

        if (metadata.RootElement.TryGetProperty("Currency", out var curProp))
        {
            var curStr = curProp.GetString();
            if (!string.IsNullOrWhiteSpace(curStr))
                currency = curStr.ToUpperInvariant();
        }

        return (faceValue, currency);
    }
}
