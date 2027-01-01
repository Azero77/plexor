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

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.AttachManagedPolicy;

public record AttachManagedPolicyCommand(Guid PrincipalId, Guid ManagedPolicyId) : ICommand<Success>;

public class AttachManagedPolicyCommandValidator : AbstractValidator<AttachManagedPolicyCommand>
{
    public AttachManagedPolicyCommandValidator()
    {
        RuleFor(x => x.PrincipalId).NotEmpty();
        RuleFor(x => x.ManagedPolicyId).NotEmpty();
    }
}

public sealed class AttachManagedPolicyCommandHandler : IRequestHandler<AttachManagedPolicyCommand, ErrorOr<Success>>
{
    private readonly IManagedPolicyRepository _managedPolicyRepository;
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPermissionEvaluatorResolver _permissionEvaluatorResolver;
    private readonly ILogger<AttachManagedPolicyCommandHandler> _logger;

    public AttachManagedPolicyCommandHandler(
        IManagedPolicyRepository managedPolicyRepository,
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IAuthorizationContextProvider authorizationContextProvider,
        IPermissionEvaluatorResolver permissionEvaluatorResolver,
        ILogger<AttachManagedPolicyCommandHandler> logger)
    {
        _managedPolicyRepository = managedPolicyRepository;
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _authorizationContextProvider = authorizationContextProvider;
        _permissionEvaluatorResolver = permissionEvaluatorResolver;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(AttachManagedPolicyCommand request, CancellationToken cancellationToken)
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

        var managedPolicy = await _managedPolicyRepository.GetById(request.ManagedPolicyId, cancellationToken);
        if (managedPolicy is null) return Error.NotFound("ManagedPolicy.NotFound", "Managed policy not found.");

        var evalResult = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
            Permissions.Identity.ManagePrincipals.Name,
            callerScope,
            tenantId.Value,
            IsPlatformPolicy: managedPolicy.Classification == ManagedPolicyClassification.Platform));
        if (evalResult.IsError)
            return evalResult.Errors;

        principal.AddPolicy(managedPolicy);
        _principalRepository.Update(principal);
        
        _logger.LogInformation("Managed policy {ManagedPolicyId} attached to Principal {PrincipalId}.", request.ManagedPolicyId, request.PrincipalId);

        return Result.Success;
    }
}
