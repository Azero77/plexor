using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Users.Commands.ResetMainDeviceCooldown;

public record ResetMainDeviceCooldownCommand(Guid TenantUserId) : ICommand<Success>;

public class ResetMainDeviceCooldownCommandValidator : AbstractValidator<ResetMainDeviceCooldownCommand>
{
    public ResetMainDeviceCooldownCommandValidator()
    {
        RuleFor(x => x.TenantUserId).NotEmpty();
    }
}

public sealed class ResetMainDeviceCooldownCommandHandler(
    IRepository<TenantUser> userRepository,
    ITenantProvider tenantProvider,
    IAuthorizationContextProvider authorizationContextProvider,
    IClock clock,
    ILogger<ResetMainDeviceCooldownCommandHandler> logger) : IRequestHandler<ResetMainDeviceCooldownCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ResetMainDeviceCooldownCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null)
            return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        var user = await userRepository.GetById(request.TenantUserId);
        if (user is null || user.TenantId != tenantId.Value)
            return Error.NotFound("User.NotFound", "User not found.");

        user.ResetMainDeviceCooldown();
        userRepository.Update(user);

        var authContextResult = authorizationContextProvider.Get(cancellationToken);
        var actorId = authContextResult.IsError || authContextResult.Value is null
            ? (Guid?)null
            : authContextResult.Value is PrincipalUserAuthorizationContext pCtx && pCtx.PrincipalId != Guid.Empty
                ? pCtx.PrincipalId
                : authContextResult.Value.Id;

        logger.LogInformation(
            "Audit: Main device cooldown reset performed. ActorId={ActorId}, TargetTenantUserId={TargetTenantUserId}, TenantId={TenantId}, TimestampUtc={TimestampUtc}.",
            actorId,
            user.Id,
            user.TenantId,
            clock.Now.ToString("O"));

        return Result.Success;
    }
}
