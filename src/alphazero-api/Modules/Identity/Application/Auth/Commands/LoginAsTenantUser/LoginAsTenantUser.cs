using AlphaZero.Modules.Identity.Application.Auth.Extensions;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Identity.Application.Auth.Commands.LoginAsTenantUser;

/// <summary>
/// Exchanges a global IdentityId (from Cognito) for a Tenant-Scoped JWT.
/// Implements Just-In-Time (JIT) provisioning for new users and registers/verifies devices.
/// </summary>
public record LoginAsTenantUserCommand(
    string IdentityId,
    Guid TenantId,
    string UserName,
    string PublicKey,
    string DeviceName,
    string Platform) : ICommand<TokenResponse>;

public record TokenResponse(string Token, Guid TenantUserId, Guid? DeviceId = null);

public class LoginAsTenantUserValidator : AbstractValidator<LoginAsTenantUserCommand>
{
    public LoginAsTenantUserValidator()
    {
        RuleFor(x => x.PublicKey)
            .NotEmpty()
            .WithMessage("PublicKey is required.");

        RuleFor(x => x.Platform)
            .IsEnumName(typeof(DevicePlatform), caseSensitive: false);
    }
}

public sealed class LoginAsTenantUserCommandHandler : IRequestHandler<LoginAsTenantUserCommand, ErrorOr<TokenResponse>>
{
    public static readonly Guid StudentRolePrincipalId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly IRepository<TenantUser> _userRepository;
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantUserPrincipalAssignmentRepository _assignmentRepository;
    private readonly ILogger<LoginAsTenantUserCommandHandler> _logger;
    private readonly IJwtProvider _jwtProvider; 
    private readonly IClock _clock;
    private readonly ITenantLifecycleGuard _tenantLifecycleGuard;

    public LoginAsTenantUserCommandHandler(
        IRepository<TenantUser> userRepository,
        IPrincipalRepository principalRepository,
        ITenantUserPrincipalAssignmentRepository assignmentRepository,
        ILogger<LoginAsTenantUserCommandHandler> logger,
        IJwtProvider jwtProvider,
        IClock clock,
        ITenantLifecycleGuard tenantLifecycleGuard)
    {
        _userRepository = userRepository;
        _principalRepository = principalRepository;
        _assignmentRepository = assignmentRepository;
        _logger = logger;
        _jwtProvider = jwtProvider;
        _clock = clock;
        _tenantLifecycleGuard = tenantLifecycleGuard;
    }

    public async Task<ErrorOr<TokenResponse>> Handle(LoginAsTenantUserCommand request, CancellationToken cancellationToken)
    {
        var tenantCheck = await _tenantLifecycleGuard.EnsureActiveAsync(request.TenantId, cancellationToken);
        if (tenantCheck.IsError)
            return tenantCheck.Errors;

        var now = _clock.Now;
        bool isNewUser = false;
        
        // 1. Find or Auto-Create TenantUser
        _userRepository.IgnoreQueryFilter();
        var user = await _userRepository.GetFirst(u => u.IdentityId == request.IdentityId && u.TenantId == request.TenantId, cancellationToken);

        if (user is null)
        {
             var createResult = TenantUser.Create(request.TenantId, request.IdentityId, request.UserName);
             if (createResult.IsError) return createResult.Errors;
             user = createResult.Value;
             _userRepository.Add(user);
             isNewUser = true;
        }

        // 2. Handle Device Registration & Assignment
        var device = user.Devices.FirstOrDefault(d => d.PublicKey == request.PublicKey);
        if (device is null)
        {
            var registerResult = user.RegisterDevice(request.DeviceName, Enum.Parse<DevicePlatform>(request.Platform, ignoreCase: true), request.PublicKey, now);
            if (registerResult.IsError) return registerResult.Errors;
            
            device = user.Devices.First(d => d.PublicKey == request.PublicKey);
            
            // If it's their very first device, set it as MainDevice automatically
            if (user.Devices.Count == 1)
            {
                var setMainResult = user.SetMainDevice(device.Id, now, skipCooldown: true);
                if (setMainResult.IsError) return setMainResult.Errors;
            }
        }

        if (!isNewUser)
        {
            _userRepository.Update(user);
        }

        // 2.5. Idempotently assign baseline StudentAccess role at ForTenant(tid)
        var tenantArn = ResourceArn.ForTenant(request.TenantId).Value;
        var existingAssignment = await _assignmentRepository.GetAssignmentAsync(
            user.Id,
            tenantArn,
            StudentRolePrincipalId,
            cancellationToken);

        if (existingAssignment is null)
        {
            var studentPrincipal = await _principalRepository.GetById(StudentRolePrincipalId, cancellationToken);
            if (studentPrincipal is null)
                return Error.NotFound("Principal.NotFound", "Baseline Student role principal not found.");

            var assignmentResult = TenantUserPrincipalAssignment.Create(
                request.TenantId,
                user,
                studentPrincipal,
                tenantArn,
                now);
            if (assignmentResult.IsError) return assignmentResult.Errors;

            _assignmentRepository.Add(assignmentResult.Value);
        }

        var additionalClaims = user.ToClaims(device, _clock);

        // 3. Generate Scoped JWT
        var token = _jwtProvider.GenerateToken(
            user.Id, 
            user.TenantId, 
            AuthenticationMethod.TenantUser,
            additionalClaims);

        _logger.LogInformation("Identity {IdentityId} logged into Tenant {TenantId} as User {UserId} with Device {DeviceId}.", 
            request.IdentityId, request.TenantId, user.Id, device.Id);

        return new TokenResponse(token, user.Id, device.Id);
    }
}

public interface IJwtProvider
{
    string GenerateToken(Guid id, Guid tenantId, AuthenticationMethod method, List<ClaimDTO>? addiotionalClaims = null);
}