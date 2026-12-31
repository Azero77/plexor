using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Policies.Commands.CreateManagedPolicy;

public record CreateManagedPolicyCommand(
    string Name,
    List<ManagedPolicyStatement> Statements,
    ManagedPolicyClassification Classification = ManagedPolicyClassification.TenantAssignable) : ICommand<Guid>;

public class CreateManagedPolicyCommandValidator : AbstractValidator<CreateManagedPolicyCommand>
{
    public CreateManagedPolicyCommandValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Statements).NotEmpty();
        RuleFor(x => x.Classification).IsInEnum();
    }
}

public sealed class CreateManagedPolicyCommandHandler : IRequestHandler<CreateManagedPolicyCommand, ErrorOr<Guid>>
{
    private readonly IManagedPolicyRepository _managedPolicyRepository;
    private readonly ILogger<CreateManagedPolicyCommandHandler> _logger;

    public CreateManagedPolicyCommandHandler(IManagedPolicyRepository managedPolicyRepository, ILogger<CreateManagedPolicyCommandHandler> logger)
    {
        _managedPolicyRepository = managedPolicyRepository;
        _logger = logger;
    }

    public async Task<ErrorOr<Guid>> Handle(CreateManagedPolicyCommand request, CancellationToken cancellationToken)
    {
        if (request.Classification == ManagedPolicyClassification.TenantAssignable)
        {
            var hasPlatformAction = request.Statements
                .SelectMany(s => s.Actions)
                .Any(action => PermissionRegistry.All.Any(p =>
                    p.Scope == PermissionScope.Platform &&
                    AuthorizationHelper.IsActionMatched(p.Name, action)));
            if (hasPlatformAction)
            {
                return Error.Validation(
                    "ManagedPolicy.PlatformActionNotAllowed",
                    "TenantAssignable managed policies cannot grant platform-scoped actions.");
            }
        }

        if (await _managedPolicyRepository.Any(p => p.Name == request.Name, cancellationToken))
        {
            return Error.Conflict("ManagedPolicy.DuplicateName", $"A managed policy with the name '{request.Name}' already exists.");
        }

        var policyId = Guid.NewGuid();

        var managedPolicy = new ManagedPolicy(policyId, request.Name, request.Statements, request.Classification);

        _managedPolicyRepository.Add(managedPolicy);
        _logger.LogInformation("Managed Policy '{PolicyName}' ({Classification}) created with ID {PolicyId}.", request.Name, request.Classification, policyId);

        return policyId;
    }
}
