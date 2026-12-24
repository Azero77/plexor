using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Commands.DeactivateTenant;

public record DeactivateTenantCommand(Guid Id) : ICommand<Success>;

public sealed class DeactivateTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<DeactivateTenantCommandHandler> logger) : IRequestHandler<DeactivateTenantCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(DeactivateTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenantRepository.GetById(request.Id, cancellationToken);
        if (tenant is null) return Error.NotFound("Tenant.NotFound", "Tenant not found.");

        var deactivateResult = tenant.Deactivate();
        if (deactivateResult.IsError) return deactivateResult.Errors;

        tenantRepository.Remove(tenant);

        logger.LogWarning("Tenant {TenantId} has been deactivated.", tenant.Id);

        return Result.Success;
    }
}
