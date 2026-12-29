using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Shared.Authorization;

public sealed record AuthorizationMatch(string MatchedPermission, ResourceArn Resource);

/// <summary>
/// Provides methods for evaluating authorization policies and determining whether a principal has the required
/// permissions to access a specified resource.
/// </summary>
public interface IPolicyEvaluatorService
{
    Task<ErrorOr<Success>> Authorize(AuthorizationContext context);

    async Task<ErrorOr<AuthorizationMatch>> AuthorizeAnyAsync(
        AuthorizationContext baseContext,
        IReadOnlyList<(string Permission, ResourceArn Resource)> requirements,
        CancellationToken ct = default)
    {
        if (requirements.Count == 0)
            return Error.Forbidden("Access.Denied", "No authorization requirements specified.");

        foreach (var (permission, resource) in requirements)
        {
            ct.ThrowIfCancellationRequested();
            var decision = await Authorize(baseContext.ForResource(permission, resource));
            if (!decision.IsError)
                return new AuthorizationMatch(permission, resource);
        }

        var names = string.Join(", ", requirements.Select(r => r.Permission).Distinct(StringComparer.Ordinal));
        return Error.Forbidden("Access.Denied", $"Missing required permission (one of: {names}).");
    }
}
