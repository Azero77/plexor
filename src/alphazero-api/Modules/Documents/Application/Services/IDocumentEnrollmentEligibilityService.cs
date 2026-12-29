namespace AlphaZero.Modules.Documents.Application.Services;

public interface IDocumentEnrollmentEligibilityService
{
    Task<bool> HasActiveEnrollmentAsync(Guid tenantId, Guid userId, Guid documentId, CancellationToken ct = default);
}
