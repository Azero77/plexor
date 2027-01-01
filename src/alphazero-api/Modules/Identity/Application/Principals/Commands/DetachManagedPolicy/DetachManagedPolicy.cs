using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.DetachManagedPolicy;

public record DetachManagedPolicyCommand(Guid PrincipalId, Guid ManagedPolicyId) : ICommand<Success>;

public class DetachManagedPolicyCommandValidator : AbstractValidator<DetachManagedPolicyCommand>
{
    public DetachManagedPolicyCommandValidator()
    {
        RuleFor(x => x.PrincipalId).NotEmpty();
        RuleFor(x => x.ManagedPolicyId).NotEmpty();
    }
}

public sealed class DetachManagedPolicyCommandHandler : IRequestHandler<DetachManagedPolicyCommand, ErrorOr<Success>>
{
    private readonly IManagedPolicyRepository _managedPolicyRepository;
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ILogger<DetachManagedPolicyCommandHandler> _logger;

    public DetachManagedPolicyCommandHandler(
        IManagedPolicyRepository managedPolicyRepository,
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IAuthorizationContextProvider authorizationContextProvider,
        ILogger<DetachManagedPolicyCommandHandler> logger)
    {
        _managedPolicyRepository = managedPolicyRepository;
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _authorizationContextProvider = authorizationContextProvider;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(DetachManagedPolicyCommand request, CancellationToken cancellationToken)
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

        await _managedPolicyRepository.RemovePolicyFromPrincipal(request.PrincipalId, request.ManagedPolicyId);
        _logger.LogInformation("Managed policy {ManagedPolicyId} detached from Principal {PrincipalId}.", request.ManagedPolicyId, request.PrincipalId);

        return Result.Success;
    }
}
