using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Services;

public sealed record PrincipalStatusResult(
    Guid PrincipalId,
    bool Exists,
    bool IsDeleted,
    Guid TenantId);

/// <summary>
/// Cross-module read-only lookup to Identity for validating independent principals
/// referenced when creating a course plan or enrolling under one.
/// </summary>
public interface IPrincipalLookupService
{
    Task<ErrorOr<PrincipalStatusResult>> GetPrincipalStatusAsync(
        Guid principalId,
        Guid tenantId,
        CancellationToken cancellationToken = default);
}

public static class PrincipalLookupServiceExtensions
{
    public static async Task<ErrorOr<Success>> EnsureActiveTenantPrincipalAsync(
        this IPrincipalLookupService lookupService,
        Guid principalId,
        Guid tenantId,
        string deletedMessage,
        CancellationToken cancellationToken = default)
    {
        var result = await lookupService.GetPrincipalStatusAsync(principalId, tenantId, cancellationToken);
        if (result.IsError) return result.Errors;

        var status = result.Value;
        if (!status.Exists || status.TenantId == Guid.Empty || status.TenantId != tenantId)
        {
            return Error.NotFound("Principal.NotFound", $"Principal '{principalId}' was not found.");
        }

        if (status.IsDeleted)
        {
            return Error.Validation("Principal.Deleted", deletedMessage);
        }

        return Result.Success;
    }
}
