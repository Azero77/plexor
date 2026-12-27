using AlphaZero.Modules.Identity.Application.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Users.Commands.ResetPrincipalPassword;

public record ResetPrincipalPasswordCommand(
    Guid UserId,
    string NewPassword) : ICommand<Success>;

public class ResetPrincipalPasswordCommandValidator : AbstractValidator<ResetPrincipalPasswordCommand>
{
    public ResetPrincipalPasswordCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8);
    }
}

public sealed class ResetPrincipalPasswordCommandHandler : IRequestHandler<ResetPrincipalPasswordCommand, ErrorOr<Success>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPermissionEvaluatorResolver _permissionEvaluatorResolver;
    private readonly IClock _clock;
    private readonly ILogger<ResetPrincipalPasswordCommandHandler> _logger;

    public ResetPrincipalPasswordCommandHandler(
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IPasswordHasher passwordHasher,
        IAuthorizationContextProvider authorizationContextProvider,
        IPermissionEvaluatorResolver permissionEvaluatorResolver,
        IClock clock,
        ILogger<ResetPrincipalPasswordCommandHandler> logger)
    {
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _passwordHasher = passwordHasher;
        _authorizationContextProvider = authorizationContextProvider;
        _permissionEvaluatorResolver = permissionEvaluatorResolver;
        _clock = clock;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(ResetPrincipalPasswordCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        var principal = await _principalRepository.GetById(request.UserId, cancellationToken);
        if (principal is null) return Error.NotFound("Principal.NotFound", "Principal not found.");

        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        if (!principal.IsGlobal && principal.TenantId != tenantId.Value)
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        if (principal.IsGlobal && !PrincipalAuthorizationHelper.IsPlatformCaller(callerScope))
        {
            return Error.Forbidden("Principal.GlobalProtected", "Global principals cannot be modified by non-platform callers.");
        }

        if (principal.PrincipalType != PrincipalType.User || principal.IsManaged)
        {
            return Error.Conflict(
                "Principal.ManagedOrRole",
                "Password reset is only allowed for local non-managed User principals.");
        }

        var evalResult = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
            Permissions.Identity.ManagePrincipals.Name,
            callerScope,
            tenantId.Value,
            TargetScope: principal.PrincipalScope));
        if (evalResult.IsError)
            return evalResult.Errors;

        var passwordHash = _passwordHasher.HashPassword(request.NewPassword);
        var resetResult = principal.ResetPassword(passwordHash);
        if (resetResult.IsError)
            return resetResult.Errors;

        _principalRepository.Update(principal);

        var authContextResult = _authorizationContextProvider.Get(cancellationToken);
        var actorId = authContextResult.IsError || authContextResult.Value is null
            ? (Guid?)null
            : authContextResult.Value is PrincipalUserAuthorizationContext pCtx && pCtx.PrincipalId != Guid.Empty
                ? pCtx.PrincipalId
                : authContextResult.Value.Id;

        _logger.LogInformation(
            "Audit: Principal password reset performed. ActorId={ActorId}, TargetPrincipalId={TargetPrincipalId}, TenantId={TenantId}, TimestampUtc={TimestampUtc}.",
            actorId,
            principal.Id,
            principal.TenantId,
            _clock.Now.ToString("O"));

        return Result.Success;
    }
}
