using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.RemovePrincipalFromUser;

public record RemovePrincipalFromUserCommand(
    Guid TenantUserId,
    Guid PrincipalId,
    string ResourceArn) : ICommand<Success>;

public class RemovePrincipalFromUserCommandValidator : AbstractValidator<RemovePrincipalFromUserCommand>
{
    public RemovePrincipalFromUserCommandValidator()
    {
        RuleFor(x => x.TenantUserId).NotEmpty();
        RuleFor(x => x.PrincipalId).NotEmpty();
        RuleFor(x => x.ResourceArn).NotEmpty();
    }
}

public sealed class RemovePrincipalFromUserCommandHandler(
    ITenantUserPrincipalAssignmentRepository repository,
    ILogger<RemovePrincipalFromUserCommandHandler> logger) : IRequestHandler<RemovePrincipalFromUserCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(RemovePrincipalFromUserCommand request, CancellationToken cancellationToken)
    {
        if (request.PrincipalId == Guid.Empty)
        {
            return Error.Validation("Principal.Empty", "PrincipalId is required to remove a principal assignment.");
        }

        var assignment = await repository.GetAssignmentAsync(
            request.TenantUserId,
            request.ResourceArn,
            request.PrincipalId,
            cancellationToken);

        if (assignment == null)
        {
            return Error.NotFound("Assignment.NotFound", "Principal assignment not found for this user, resource, and principal.");
        }

        repository.Remove(assignment);

        logger.LogWarning("Principal {PrincipalId} removed from User {UserId} for Resource {ResourceArn}.",
            request.PrincipalId, request.TenantUserId, request.ResourceArn);

        return Result.Success;
    }
}
