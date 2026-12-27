using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;
using AlphaZero.Modules.Library.Application.Libraries.Queries.GetLibrary;
using AlphaZero.Modules.Library.Application.RedemptionAuditLogs.GetRedemptionLogs;
using AlphaZero.Modules.Library.Domain;
using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Library.Application.Queries;

public interface ILibraryQueryService
{
    Task<PagedResult<LibraryDto>> ListLibrariesAsync(int page, int perPage, CancellationToken cancellationToken = default);
    Task<LibraryDto?> GetLibraryByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<PagedResult<RedemptionAuditLogDto>> GetRedemptionLogsAsync(
        Guid libraryId,
        DateOnly? from,
        DateOnly? to,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    Task<PagedResult<AccessCodeSummaryDto>> SearchAccessCodesAsync(
        Guid? libraryId,
        string? codeHash,
        Guid? batchId,
        AccessCodeStatus? status,
        int page,
        int perPage,
        CancellationToken cancellationToken = default);

    Task<BatchStatusDto?> GetBatchStatusAsync(
        Guid batchId,
        CancellationToken cancellationToken = default);

    Task<PagedResult<LibraryAuditLogDto>> GetAuditLogsAsync(
        Guid? libraryId,
        string? action,
        DateOnly? from,
        DateOnly? to,
        int page,
        int perPage,
        CancellationToken cancellationToken = default);
}
