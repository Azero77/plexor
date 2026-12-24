using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Commands.SuspendTenant;

public record SuspendTenantCommand(Guid Id) : ICommand<Success>;

public sealed class SuspendTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<SuspendTenantCommandHandler> logger) : IRequestHandler<SuspendTenantCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(SuspendTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenantRepository.GetById(request.Id, cancellationToken);
        if (tenant is null) return Error.NotFound("Tenant.NotFound", "Tenant not found.");

        var suspendResult = tenant.Suspend();
        if (suspendResult.IsError) return suspendResult.Errors;

        tenantRepository.Update(tenant);

        logger.LogInformation("Tenant {TenantId} has been suspended.", tenant.Id);

        return Result.Success;
    }
}
