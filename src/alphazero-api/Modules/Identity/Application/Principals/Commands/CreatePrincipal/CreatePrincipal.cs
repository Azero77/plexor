using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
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

namespace AlphaZero.Modules.Identity.Application.Principals.Commands.CreatePrincipal;

public sealed record InlinePolicyInput(string Name, List<PolicyStatement> Statements);

public record CreatePrincipalCommand(
    string Username, 
    string Password,
    string PrincipalType, 
    string? PrincipalScope, 
    string Name,
    IReadOnlyCollection<Guid>? ManagedPolicyIds = null,
    IReadOnlyCollection<InlinePolicyInput>? InlinePolicies = null) : ICommand<Guid>;

public class CreatePrincipalCommandValidator : AbstractValidator<CreatePrincipalCommand>
{
    public CreatePrincipalCommandValidator()
    {
        RuleFor(x => x.Username).NotEmpty();
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.PrincipalType)
            .NotEmpty()
            .IsEnumName(typeof(PrincipalType), caseSensitive: false)
            .WithMessage("Invalid principal type.");
        RuleFor(x => x.PrincipalScope)
            .NotEmpty()
            .When(x => string.Equals(x.PrincipalType, nameof(PrincipalType.User), StringComparison.OrdinalIgnoreCase))
            .WithMessage("PrincipalScope is required for User principals.");
        RuleForEach(x => x.InlinePolicies).ChildRules(policy =>
        {
            policy.RuleFor(p => p.Name).NotEmpty().MaximumLength(100);
            policy.RuleFor(p => p.Statements).NotEmpty();
        });
    }
}

public sealed class CreatePrincipalCommandHandler : IRequestHandler<CreatePrincipalCommand, ErrorOr<Guid>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly IManagedPolicyRepository _managedPolicyRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPermissionEvaluatorResolver _permissionEvaluatorResolver;
    private readonly ILogger<CreatePrincipalCommandHandler> _logger;

    public CreatePrincipalCommandHandler(
        IPrincipalRepository principalRepository,
        IManagedPolicyRepository managedPolicyRepository,
        ITenantProvider tenantProvider,
        IPasswordHasher passwordHasher,
        IAuthorizationContextProvider authorizationContextProvider,
        IPermissionEvaluatorResolver permissionEvaluatorResolver,
        ILogger<CreatePrincipalCommandHandler> logger)
    {
        _principalRepository = principalRepository;
        _managedPolicyRepository = managedPolicyRepository;
        _tenantProvider = tenantProvider;
        _passwordHasher = passwordHasher;
        _authorizationContextProvider = authorizationContextProvider;
        _permissionEvaluatorResolver = permissionEvaluatorResolver;
        _logger = logger;
    }

    public async Task<ErrorOr<Guid>> Handle(CreatePrincipalCommand request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null) return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");

        var principalType = Enum.Parse<PrincipalType>(request.PrincipalType, ignoreCase: true);
        if (principalType == PrincipalType.User && string.IsNullOrWhiteSpace(request.PrincipalScope))
        {
            return Error.Validation("Principal.ScopeRequired", "PrincipalScope is required for User principals.");
        }

        ResourcePattern? targetScope = null;
        if (request.PrincipalScope is not null)
        {
            var targetScopeResult = ResourcePattern.Create(request.PrincipalScope);
            if (targetScopeResult.IsError) return targetScopeResult.Errors;
            targetScope = targetScopeResult.Value;
        }

        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        var evalResult = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
            Permissions.Identity.ManagePrincipals.Name,
            callerScope,
            tenantId.Value,
            TargetScope: targetScope));
        if (evalResult.IsError)
            return evalResult.Errors;

        // Validate all managed and inline policies before persisting anything so creation stays atomic.
        var policiesToAttach = new List<IPolicy>();

        if (request.ManagedPolicyIds is { Count: > 0 })
        {
            foreach (var managedPolicyId in request.ManagedPolicyIds.Distinct())
            {
                var managedPolicy = await _managedPolicyRepository.GetById(managedPolicyId, cancellationToken);
                if (managedPolicy is null)
                    return Error.NotFound("ManagedPolicy.NotFound", "Managed policy not found.");

                var policyEval = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
                    Permissions.Identity.ManagePrincipals.Name,
                    callerScope,
                    tenantId.Value,
                    IsPlatformPolicy: managedPolicy.Classification == ManagedPolicyClassification.Platform));
                if (policyEval.IsError)
                    return policyEval.Errors;

                policiesToAttach.Add(managedPolicy);
            }
        }

        if (request.InlinePolicies is { Count: > 0 })
        {
            foreach (var inlineInput in request.InlinePolicies)
            {
                var targetResources = inlineInput.Statements.SelectMany(s => s.Resources).ToList();
                var hasPlatformAction = inlineInput.Statements
                    .SelectMany(s => s.Actions)
                    .Any(action => PermissionRegistry.All.Any(p =>
                        p.Scope == PermissionScope.Platform &&
                        AuthorizationHelper.IsActionMatched(p.Name, action)));

                var policyEval = _permissionEvaluatorResolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
                    Permissions.Identity.ManagePrincipals.Name,
                    callerScope,
                    tenantId.Value,
                    TargetResources: targetResources,
                    IsPlatformPolicy: hasPlatformAction));
                if (policyEval.IsError)
                    return policyEval.Errors;

                var inlinePolicy = new InlinePolicy(Guid.NewGuid(), inlineInput.Name, tenantId.Value);
                foreach (var statement in inlineInput.Statements)
                {
                    var addResult = inlinePolicy.AddStatement(statement);
                    if (addResult.IsError)
                        return addResult.Errors;
                }

                policiesToAttach.Add(inlinePolicy);
            }
        }

        if (await _principalRepository.Any(p => p.Username == request.Username && p.TenantId == tenantId.Value, cancellationToken))
        {
            return Error.Conflict("Principal.DuplicateUsername", $"A principal with the username '{request.Username}' already exists in this tenant.");
        }

        var passwordHash = _passwordHasher.HashPassword(request.Password);

        var principalId = Guid.NewGuid();
        var principalResult = Principal.Create(
            principalId, 
            request.Username, 
            passwordHash, 
            request.Name, 
            principalType, 
            request.PrincipalScope, 
            tenantId.Value);

        if (principalResult.IsError) return principalResult.Errors;

        var principal = principalResult.Value;
        foreach (var policy in policiesToAttach)
        {
            principal.AddPolicy(policy);
        }

        _principalRepository.Add(principal);
        _logger.LogInformation("Principal {PrincipalId} (Username: {Username}) created in Tenant {TenantId} with {PolicyCount} policies.", 
            principalId, request.Username, tenantId.Value, policiesToAttach.Count);

        return principalId;
    }
}
