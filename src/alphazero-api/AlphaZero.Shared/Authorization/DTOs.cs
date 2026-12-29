using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Security.Claims;

namespace AlphaZero.Shared.Authorization;


public delegate ResourceArn GlobalResourceArnResolver(object request);
public delegate ResourceArn TenantScopedResourceArnResolver(object request, Guid TenantId);
public delegate IReadOnlyList<(string Permission, ResourceArn Resource)> AccessControlAnyResolver(object request, Guid? tenantId);
public record GlobalAccessControlRequirement(string Action, GlobalResourceArnResolver resourceArnFactory);
public record AccessControlWithTenantRequirement(string Action, TenantScopedResourceArnResolver resourceArnFactory);
public record AccessControlAnyRequirement(AccessControlAnyResolver RequirementsFactory);

public static class EndpointExtensions
{
    public const string MatchedPermissionItemKey = "__IAM_MatchedPermission__";

    public static string? GetMatchedPermission(this HttpContext httpContext) =>
        httpContext.Items.TryGetValue(MatchedPermissionItemKey, out var value) ? value as string : null;

    public static void AccessControlAny<TRequest>(
        this Endpoint<TRequest> endpoint,
        IReadOnlyList<(string Permission, ResourceArn Resource)> requirements)
        where TRequest : notnull =>
        endpoint.Definition.Metadata(new AccessControlAnyRequirement((_, _) => requirements));

    public static void AccessControlAny<TRequest, TResponse>(
        this Endpoint<TRequest, TResponse> endpoint,
        IReadOnlyList<(string Permission, ResourceArn Resource)> requirements)
        where TRequest : notnull =>
        endpoint.Definition.Metadata(new AccessControlAnyRequirement((_, _) => requirements));

    public static void AccessControlAny<TRequest>(
        this Endpoint<TRequest> endpoint,
        Func<TRequest, Guid?, IReadOnlyList<(string Permission, ResourceArn Resource)>> requirementsFactory)
        where TRequest : notnull =>
        endpoint.Definition.Metadata(new AccessControlAnyRequirement((req, tenantId) => requirementsFactory((TRequest)req, tenantId)));

    public static void AccessControlAny<TRequest, TResponse>(
        this Endpoint<TRequest, TResponse> endpoint,
        Func<TRequest, Guid?, IReadOnlyList<(string Permission, ResourceArn Resource)>> requirementsFactory)
        where TRequest : notnull =>
        endpoint.Definition.Metadata(new AccessControlAnyRequirement((req, tenantId) => requirementsFactory((TRequest)req, tenantId)));
    public static void AccessControl<TRequest>(this Endpoint<TRequest> endpoint, string action, Func<TRequest, ResourceArn> resourceArnFactory)
        where TRequest : notnull
    {
        var requirement = new GlobalAccessControlRequirement(action, req => resourceArnFactory((TRequest)req));
        endpoint.Definition.Metadata(requirement);

    }

    public static void AccessControl<TRequest, TResponse>(this Endpoint<TRequest, TResponse> endpoint, string action, Func<TRequest, ResourceArn> resourceArnFactory)
        where TRequest : notnull
    {
        var requirement = new GlobalAccessControlRequirement(action, req => resourceArnFactory((TRequest)req));
        endpoint.Definition.Metadata(requirement);
    }
    public static void AccessControl<TRequest>(this Endpoint<TRequest> endpoint, string action, Func<TRequest, Guid, ResourceArn> resourceArnFactory)
        where TRequest : notnull
    {
        var requirement = new AccessControlWithTenantRequirement(action, (req, tenantId) => resourceArnFactory((TRequest)req, tenantId));
        endpoint.Definition.Metadata(requirement);
    }

    public static void AccessControl<TRequest, TResponse>(this Endpoint<TRequest,TResponse> endpoint, string action, Func<TRequest, Guid, ResourceArn> resourceArnFactory)
        where TRequest : notnull
    {
        var requirement = new AccessControlWithTenantRequirement(action, (req, tenantId) => resourceArnFactory((TRequest)req, tenantId));
        endpoint.Definition.Metadata(requirement);
    }
    public static RouteHandlerBuilder AccessControl(this RouteHandlerBuilder builder, string action, Func<HttpContext, ResourceArn> resourceArnFactory)
    {
        var requirement = new GlobalAccessControlRequirement(action, req => resourceArnFactory((HttpContext)req));

        return builder.WithMetadata(requirement)
            .AddEndpointFilter(MinimalApiAccessControlFilter);
    }

    public static RouteHandlerBuilder AccessControl(this RouteHandlerBuilder builder, string action, Func<HttpContext,Guid, ResourceArn> resourceArnFactory)
    {
        var requirement = new AccessControlWithTenantRequirement(action, (req, tenantId) => resourceArnFactory((HttpContext)req, tenantId));

        return builder.WithMetadata(requirement)
            .AddEndpointFilter(MinimalApiAccessControlFilter);
    }

    private static async ValueTask<object?> MinimalApiAccessControlFilter(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var httpContext = invocationContext.HttpContext;
        var config = httpContext.RequestServices.GetService<IConfiguration>();
        var env = httpContext.RequestServices.GetService<IHostEnvironment>();

        if (env is not null && (env.IsDevelopment() || env.IsEnvironment("Testing")) &&
            config is not null && config.GetValue<bool>("Testing:BypassIAM"))
        {
            var bypassLifecycleFailure = await CheckTenantLifecycleAsync(httpContext);
            if (bypassLifecycleFailure is not null)
            {
                return bypassLifecycleFailure;
            }

            return await next(invocationContext);
        }

        if (httpContext.User?.Identity?.IsAuthenticated != true)
        {
            return Results.Unauthorized();
        }

        var authProvider = httpContext.RequestServices.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = httpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();

        var authResult = authProvider.Get(httpContext.RequestAborted);
        if (authResult.IsError)
        {
            return Results.Forbid();
        }

        var authContext = authResult.Value;
        if (authContext is null || string.IsNullOrEmpty(authContext.RequiredPermission))
        {
            return Results.Forbid();
        }

        var result = await evaluator.Authorize(authContext);
        if (result.IsError)
        {
            return Results.Forbid();
        }

        var lifecycleFailure = await CheckTenantLifecycleAsync(httpContext);
        if (lifecycleFailure is not null)
        {
            return lifecycleFailure;
        }

        return await next(invocationContext);
    }

    private static async Task<IResult?> CheckTenantLifecycleAsync(HttpContext httpContext)
    {
        var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(httpContext, httpContext.RequestAborted);
        if (lifecycleFailure is null)
        {
            return null;
        }

        var body = UnifiedErrorBody.From(lifecycleFailure.Value.Errors, lifecycleFailure.Value.StatusCode);
        return Results.Json(body, statusCode: lifecycleFailure.Value.StatusCode);
    }
}

public class IAMPreprocessor : IGlobalPreProcessor
{
    public async Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
    {
        if (context.Request is not null)
        {
            context.HttpContext.Items["__FastEndpoints_Request__"] = context.Request;
        }

        var endpoint = context.HttpContext.GetEndpoint();
        var anyRequirement = endpoint?.Metadata.GetMetadata<AccessControlAnyRequirement>();
        var hasAccessControl = endpoint?.Metadata.GetMetadata<GlobalAccessControlRequirement>() is not null
            || endpoint?.Metadata.GetMetadata<AccessControlWithTenantRequirement>() is not null
            || anyRequirement is not null;

        var authProvider = context.HttpContext.RequestServices.GetRequiredService<IAuthorizationContextProvider>();
        var evaluator = context.HttpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();

        var authResult = authProvider.Get(ct);

        if (authResult.IsError)
        {
            // External IDP tokens (e.g., Keycloak/Cognito on exchange-tenant-token) carry non-GUID `sub` claims.
            // On endpoints without an IAM AccessControl requirement, allow the endpoint to validate identity claims.
            if (!hasAccessControl && authResult.FirstError.Code == "Auth.InvalidClaims")
            {
                return;
            }

            await context.HttpContext.Response.SendForbiddenAsync(ct);
            return;
        }

        var authContext = authResult.Value;
        if (anyRequirement is not null)
        {
            if (authContext is null || string.IsNullOrWhiteSpace(authContext.AuthenticationMethod))
            {
                await context.HttpContext.Response.SendForbiddenAsync(ct);
                return;
            }

            var requirements = anyRequirement.RequirementsFactory(
                context.Request ?? (object)context.HttpContext,
                authContext.TenantId);
            var matchResult = await evaluator.AuthorizeAnyAsync(authContext, requirements, ct);
            if (matchResult.IsError)
            {
                await context.HttpContext.Response.SendForbiddenAsync(ct);
                return;
            }

            context.HttpContext.Items[EndpointExtensions.MatchedPermissionItemKey] = matchResult.Value.MatchedPermission;
            return;
        }

        if (authContext is null || string.IsNullOrEmpty(authContext.RequiredPermission))
        {
            return;
        }

        var result = await evaluator.Authorize(authContext);

        if (result.IsError)
        {
            await context.HttpContext.Response.SendForbiddenAsync(ct);
            return;
        }
    }
}
public class IAMDevPreprocessor : IGlobalPreProcessor
{
    public Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
    {
        // Dev/bypass skips EVALUATION only, not the context build-up: the request-side guards
        // (issue #34 story #10) read the AccessControl envelope (the provider attaches
        // RequiredPermission/ResourcePath from this stashed typed request), so dev stashes
        // exactly like the enforcing preprocessor above. Without this, bypass-mode contexts
        // degrade to "no permission metadata" and every envelope-gated guard would fail-open
        // or lock out the admin path.
        if (context.Request is not null)
        {
            context.HttpContext.Items["__FastEndpoints_Request__"] = context.Request;
        }

        context.HttpContext.Items.Remove(EndpointExtensions.MatchedPermissionItemKey);
        return Task.CompletedTask; // dev for skipping authorization
    }
}

public enum AuthenticationMethod
{
    Principal,
    TenantUser,
    GlobalUser,
    System
}

public record ClaimDTO(string Key, string Value);


