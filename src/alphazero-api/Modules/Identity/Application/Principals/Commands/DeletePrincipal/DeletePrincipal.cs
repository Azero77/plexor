using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.DeletePrincipal;

public record DeletePrincipalCommand(Guid PrincipalId) : ICommand<Success>;

public class DeletePrincipalCommandValidator : AbstractValidator<DeletePrincipalCommand>
{
    public DeletePrincipalCommandValidator()
    {
        RuleFor(x => x.PrincipalId).NotEmpty();
    }
}

public sealed class DeletePrincipalCommandHandler : IRequestHandler<DeletePrincipalCommand, ErrorOr<Success>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<DeletePrincipalCommandHandler> _logger;

    public DeletePrincipalCommandHandler(
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        ILogger<DeletePrincipalCommandHandler> logger)
    {
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(DeletePrincipalCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        var principal = await _principalRepository.GetById(request.PrincipalId, cancellationToken);
        if (principal is null) return Error.NotFound("Principal.NotFound", "Principal not found.");

        if (principal.IsGlobal)
        {
            return Error.Validation("Principal.GlobalProtected", "Global principals cannot be deleted.");
        }

        if (principal.TenantId != tenantId.Value)
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        if (principal.IsDeleted)
        {
            return Result.Success;
        }

        principal.MarkDeleted();
        _principalRepository.Update(principal);

        _logger.LogInformation("Principal {PrincipalId} soft-deleted in Tenant {TenantId}.", request.PrincipalId, tenantId.Value);

        return Result.Success;
    }
}
