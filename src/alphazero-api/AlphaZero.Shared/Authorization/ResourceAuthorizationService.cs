using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Shared.Authorization;

public sealed class ResourceAuthorizationService(
    IAuthorizationContextProvider contextProvider,
    IPolicyEvaluatorService policyEvaluator)
{
    public async Task<ErrorOr<Success>> AuthorizeAsync(
        string permission,
        ResourceArn resource,
        CancellationToken ct = default)
    {
        var baseContext = GetRequiredContext(ct);
        if (baseContext.IsError)
            return baseContext.Errors;

        return await policyEvaluator.Authorize(baseContext.Value.ForResource(permission, resource));
    }

    public async Task<ErrorOr<AuthorizationMatch>> AuthorizeAnyAsync(
        IReadOnlyList<(string Permission, ResourceArn Resource)> requirements,
        CancellationToken ct = default)
    {
        var baseContext = GetRequiredContext(ct);
        if (baseContext.IsError)
            return baseContext.Errors;

        return await policyEvaluator.AuthorizeAnyAsync(baseContext.Value, requirements, ct);
    }

    private ErrorOr<AuthorizationContext> GetRequiredContext(CancellationToken ct)
    {
        var result = contextProvider.Get(ct);
        if (result.IsError)
            return result.Errors;

        if (result.Value is null || string.IsNullOrWhiteSpace(result.Value.AuthenticationMethod))
            return Error.Forbidden("Auth.Unauthenticated", "Ambient authorization context is required.");

        return result.Value;
    }
}
