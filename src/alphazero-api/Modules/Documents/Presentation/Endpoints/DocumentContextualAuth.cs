using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Documents.Presentation.Endpoints;

internal static class DocumentContextualAuth
{
    public const string ContextHeaderName = "X-Context-Resource-Arn";

    public static async Task<IResult?> AuthorizeAsync(
        HttpContext httpContext,
        string requiredPermission,
        Func<Guid, ResourceArn> targetArnFactory,
        string? contextResourceArn,
        bool isMutating,
        bool isUpload = false)
    {
        if (httpContext.User?.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();

        var ct = httpContext.RequestAborted;
        var services = httpContext.RequestServices;
        var authProvider = services.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = services.GetRequiredService<IPolicyEvaluatorService>();
        var tenantProvider = services.GetRequiredService<ITenantProvider>();

        var tenantId = tenantProvider.GetTenant();
        var authResult = authProvider.Get(ct);
        if (tenantId is null || tenantId == Guid.Empty || authResult.IsError || authResult.Value is null)
            return Denied();

        var authContext = authResult.Value;
        if (string.IsNullOrWhiteSpace(authContext.AuthenticationMethod))
            return Denied();

        var hasContext = !string.IsNullOrWhiteSpace(contextResourceArn);
        if (hasContext)
        {
            if (!ResourceArn.TryParse(contextResourceArn!, out var parsedContext))
                return ToErrorResult(Error.Validation("Access.InvalidContextArn", "Invalid context resource ARN format."));

            if (!Guid.TryParse(parsedContext.TenantIdString, out var contextTenantId) || contextTenantId != tenantId.Value)
                return Denied();
        }

        var targetArn = targetArnFactory(tenantId.Value);
        var flatResult = await evaluator.Authorize(authContext.ForResource(requiredPermission, targetArn));

        if (!flatResult.IsError)
        {
            if (isUpload && hasContext)
            {
                var verifyResult = await CallRouterAsync(
                    services, tenantId.Value, authContext, contextResourceArn!, null, requiredPermission, false, ct);
                if (verifyResult is not null)
                    return verifyResult;
            }
        }
        else
        {
            if (flatResult.FirstError.Code == "Access.ExplicitDeny")
                return ToErrorResult(Error.Forbidden("Access.ExplicitDeny", "Explicit deny."));

            if (!hasContext)
                return Denied();

            var contextualResult = await CallRouterAsync(
                services,
                tenantId.Value,
                authContext,
                contextResourceArn!,
                isUpload ? null : targetArn.Value,
                requiredPermission,
                isMutating,
                ct);
            if (contextualResult is not null)
                return contextualResult;
        }

        var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(httpContext, ct);
        if (lifecycleFailure is not null)
        {
            var statusCode = lifecycleFailure.Value.StatusCode;
            var errors = lifecycleFailure.Value.Errors;
            return Results.Json(
                new
                {
                    status = statusCode,
                    title = errors.Count == 1 ? errors[0].Code : "Request.Failed",
                    errors = errors.Select(ErrorDto.From).ToList()
                },
                statusCode: statusCode);
        }

        return null;
    }

    private static async Task<IResult?> CallRouterAsync(
        IServiceProvider services,
        Guid tenantId,
        AuthorizationContext authContext,
        string contextResourceArn,
        string? targetResourceArn,
        string requiredPermission,
        bool isMutating,
        CancellationToken ct)
    {
        var router = services.GetRequiredService<IContextualAuthorizationRouter>();
        var result = await router.AuthorizeAsync(
            new AuthorizeContextualActionRequest(
                tenantId,
                authContext.Id,
                authContext.AuthenticationMethod,
                contextResourceArn,
                targetResourceArn,
                requiredPermission,
                isMutating),
            ct);

        if (result.IsError)
        {
            var first = result.FirstError;
            if (first.NumericType == StatusCodes.Status503ServiceUnavailable)
            {
                return Results.Json(
                    new
                    {
                        status = StatusCodes.Status503ServiceUnavailable,
                        title = first.Code,
                        errors = new[] { ErrorDto.From(first) }
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (first.Type == ErrorType.Validation)
                return ToErrorResult(first);

            return Denied();
        }

        if (!result.Value.Allowed)
        {
            if (result.Value.IsSharedAcrossContainers || result.Value.ErrorCode == "Resource.SharedAcrossContainers")
                return ToErrorResult(Error.Conflict("Resource.SharedAcrossContainers", "Resource is shared across multiple containers."));

            return Denied();
        }

        return null;
    }

    private static IResult Denied() => ToErrorResult(Error.Forbidden("Access.Denied", "Access denied."));

    private static IResult ToErrorResult(Error error) => new List<Error> { error }.ToMinimalResult();
}
