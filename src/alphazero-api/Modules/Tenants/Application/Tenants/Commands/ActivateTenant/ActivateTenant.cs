using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Commands.ActivateTenant;

public record ActivateTenantCommand(Guid Id) : ICommand<Success>;

public sealed class ActivateTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<ActivateTenantCommandHandler> logger) : IRequestHandler<ActivateTenantCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ActivateTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenantRepository.GetById(request.Id, cancellationToken);
        if (tenant is null) return Error.NotFound("Tenant.NotFound", "Tenant not found.");

        var activateResult = tenant.Activate();
        if (activateResult.IsError) return activateResult.Errors;

        tenantRepository.Update(tenant);

        logger.LogInformation("Tenant {TenantId} has been activated.", tenant.Id);

        return Result.Success;
    }
}
