using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.DetachInlinePolicy;

public record DetachInlinePolicyCommand(Guid PrincipalId, Guid PolicyId) : ICommand<Success>;

public class DetachInlinePolicyCommandValidator : AbstractValidator<DetachInlinePolicyCommand>
{
    public DetachInlinePolicyCommandValidator()
    {
        RuleFor(x => x.PrincipalId).NotEmpty();
        RuleFor(x => x.PolicyId).NotEmpty();
    }
}

public sealed class DetachInlinePolicyCommandHandler : IRequestHandler<DetachInlinePolicyCommand, ErrorOr<Success>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ILogger<DetachInlinePolicyCommandHandler> _logger;

    public DetachInlinePolicyCommandHandler(
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IAuthorizationContextProvider authorizationContextProvider,
        ILogger<DetachInlinePolicyCommandHandler> logger)
    {
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _authorizationContextProvider = authorizationContextProvider;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(DetachInlinePolicyCommand request, CancellationToken cancellationToken)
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

        principal.RemovePolicy(request.PolicyId);
        _principalRepository.Update(principal);
        
        _logger.LogInformation("Policy {PolicyId} detached from Principal {PrincipalId}.", request.PolicyId, request.PrincipalId);

        return Result.Success;
    }
}
