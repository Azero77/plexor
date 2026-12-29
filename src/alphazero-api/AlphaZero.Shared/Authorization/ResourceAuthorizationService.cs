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

        return await AuthorizeAsync(baseContext.Value, new PermissionRequirement(permission, resource), ct);
    }

    public async Task<ErrorOr<Success>> AuthorizeAsync(
        AuthorizationContext context,
        PermissionRequirement requirement,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return await policyEvaluator.Authorize(context.ForResource(requirement.Permission, requirement.Resource));
    }

    public async Task<ErrorOr<AuthorizationMatch>> AuthorizeAnyAsync(
        IReadOnlyList<PermissionRequirement> requirements,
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
            return Error.Unauthorized("Auth.Unauthenticated", "Ambient authorization context is required.");

        return result.Value;
    }
}
