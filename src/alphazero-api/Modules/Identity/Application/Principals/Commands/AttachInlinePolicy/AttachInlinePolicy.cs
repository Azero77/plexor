using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.AttachInlinePolicy;

public record AttachInlinePolicyCommand(
    Guid PrincipalId,
    string PolicyName,
    List<PolicyStatement> Statements) : ICommand<Success>;

public class AttachInlinePolicyCommandValidator : AbstractValidator<AttachInlinePolicyCommand>
{
    public AttachInlinePolicyCommandValidator()
    {
        RuleFor(x => x.PrincipalId).NotEmpty();
        RuleFor(x => x.PolicyName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Statements).NotEmpty();
    }
}

public sealed class AttachInlinePolicyCommandHandler : IRequestHandler<AttachInlinePolicyCommand, ErrorOr<Success>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPermissionEvaluatorResolver _permissionEvaluatorResolver;
    private readonly ILogger<AttachInlinePolicyCommandHandler> _logger;

    public AttachInlinePolicyCommandHandler(
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IAuthorizationContextProvider authorizationContextProvider,
        IPermissionEvaluatorResolver permissionEvaluatorResolver,
        ILogger<AttachInlinePolicyCommandHandler> logger)
    {
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _authorizationContextProvider = authorizationContextProvider;
        _permissionEvaluatorResolver = permissionEvaluatorResolver;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(AttachInlinePolicyCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        var principal = await _principalRepository.GetById(request.PrincipalId, cancellationToken);
        if (principal is null) return Error.NotFound("Principal.NotFound", "Principal not found.");

        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        if (principal.IsGlobal && !PrincipalAuthorizationHelper.IsPlatformCaller(callerScope))
        {
            return Error.Forbidden("Principal.GlobalProtected", "Global principals cannot be modified by non-platform callers.");
        }

        if (!principal.IsGlobal && principal.TenantId != tenantId.Value)
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        var targetResources = request.Statements.SelectMany(s => s.Resources).ToList();
        var hasPlatformAction = request.Statements
            .SelectMany(s => s.Actions)
            .Any(action => PermissionRegistry.All.Any(p =>
                p.Scope == PermissionScope.Platform &&
                AuthorizationHelper.IsActionMatched(p.Name, action)));
        var evalResult = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
            Permissions.Identity.ManagePrincipals.Name,
            callerScope,
            tenantId.Value,
            TargetResources: targetResources,
            IsPlatformPolicy: hasPlatformAction));
        if (evalResult.IsError)
            return evalResult.Errors;

        var policy = new InlinePolicy(Guid.NewGuid(), request.PolicyName, tenantId.Value);
        foreach (var statement in request.Statements)
        {
            var result = policy.AddStatement(statement);
            if (result.IsError)
            {
                return result;
            }
        }

        principal.AddPolicy(policy);
        _principalRepository.Update(principal);
        
        _logger.LogInformation("Inline policy '{PolicyName}' attached to Principal {PrincipalId}.", request.PolicyName, request.PrincipalId);

        return Result.Success;
    }
}
