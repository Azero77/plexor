using AlphaZero.Modules.Identity.Application.Principals.Commands.AttachInlinePolicy;
using AlphaZero.Modules.Identity.Application.Principals.Commands.AttachManagedPolicy;
using AlphaZero.Modules.Identity.Application.Principals.Commands.CreatePrincipal;
using AlphaZero.Modules.Identity.Application.Principals.Commands.DetachInlinePolicy;
using AlphaZero.Modules.Identity.Application.Principals.Commands.DetachManagedPolicy;
using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;
using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalPolicies;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using AlphaZero.Shared.Infrastructure.Tenats;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class PrincipalSecurityAndEscalationTests
{
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();

    private readonly IPrincipalRepository _principalRepository = Substitute.For<IPrincipalRepository>();
    private readonly IManagedPolicyRepository _managedPolicyRepository = Substitute.For<IManagedPolicyRepository>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPasswordHasher _passwordHasher = Substitute.For<IPasswordHasher>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IPermissionEvaluatorResolver _evaluatorResolver =
        new PermissionEvaluatorResolver([new ManagePrincipalsPermissionEvaluator()]);

    public PrincipalSecurityAndEscalationTests()
    {
        _tenantProvider.GetTenant().Returns(TenantA);
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("hashed-password");
        SetCallerScope($"az:*:{TenantA}:*");
    }

    private void SetCallerScope(string? scope)
    {
        var context = new PrincipalUserAuthorizationContext
        {
            Id = Guid.NewGuid(),
            PrincipalId = Guid.NewGuid(),
            AuthenticationMethod = nameof(AuthenticationMethod.Principal),
            TenantId = TenantA,
            PrincipalScope = scope
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)context);
    }

    private static Principal MakePrincipal(Guid tenantId, string? scope = null, PrincipalType type = PrincipalType.User) =>
        Principal.Create(Guid.NewGuid(), "user-" + Guid.NewGuid().ToString("N")[..6], "hash", "Test User", type, scope, tenantId).Value;

    private static ManagedPolicy MakePolicy(string name, ManagedPolicyClassification classification) =>
        new(Guid.NewGuid(), name, [new ManagedPolicyStatement("Sid1", ["courses:View"], true)], classification);

    private static PolicyStatement MakeInlineStatement(params string[] resources) =>
        PolicyStatement.Create("Sid1", ["courses:View"], true, resources.Select(r => ResourcePattern.Create(r).Value).ToList()).Value;

    // --- GetPrincipalPolicies ---

    [Fact]
    public async Task GetPrincipalPolicies_Should_ReturnUnauthorized_WhenTenantMissing()
    {
        _tenantProvider.GetTenant().Returns((Guid?)null);
        var handler = new GetPrincipalPoliciesQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalPoliciesQuery(Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task GetPrincipalPolicies_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new GetPrincipalPoliciesQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalPoliciesQuery(other.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task GetPrincipalPolicies_Should_ReturnNotFound_WhenTenantCallerRequestsGlobalPrincipal()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new GetPrincipalPoliciesQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalPoliciesQuery(global.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task GetPrincipalPolicies_Should_Succeed_WhenSameTenantOrGlobalForPlatformCaller()
    {
        var same = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        _principalRepository.GetById(same.Id, Arg.Any<CancellationToken>()).Returns(same);
        var handler = new GetPrincipalPoliciesQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var sameResult = await handler.Handle(new GetPrincipalPoliciesQuery(same.Id), CancellationToken.None);
        sameResult.IsError.Should().BeFalse();

        SetCallerScope(ResourcePattern.All.Value);
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);

        var globalResult = await handler.Handle(new GetPrincipalPoliciesQuery(global.Id), CancellationToken.None);
        globalResult.IsError.Should().BeFalse();
    }

    // --- GetPrincipalById ---

    [Fact]
    public async Task GetPrincipalById_Should_ReturnNotFound_WhenTenantCallerRequestsGlobalPrincipal()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new GetPrincipalByIdQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalByIdQuery(global.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task GetPrincipalById_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new GetPrincipalByIdQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalByIdQuery(other.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task GetPrincipalById_Should_Succeed_WhenPlatformCallerRequestsGlobalPrincipal()
    {
        SetCallerScope(ResourcePattern.All.Value);
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new GetPrincipalByIdQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);

        var result = await handler.Handle(new GetPrincipalByIdQuery(global.Id), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Id.Should().Be(global.Id);
    }

    // --- AttachInlinePolicy ---

    [Fact]
    public async Task AttachInlinePolicy_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var cmd = new AttachInlinePolicyCommand(other.Id, "Pol", [MakeInlineStatement($"az:course:{TenantA}:*")]);
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task AttachInlinePolicy_Should_ForbidGlobalPrincipalMutation_ForTenantCaller()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var cmd = new AttachInlinePolicyCommand(global.Id, "Pol", [MakeInlineStatement($"az:course:{TenantA}:*")]);
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
    }

    [Theory]
    [InlineData("az:*:*:*")]
    [InlineData("az:platform:global:platform/root")]
    public async Task AttachInlinePolicy_Should_ForbidOutOfScopeResource(string resource)
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var cmd = new AttachInlinePolicyCommand(target.Id, "Escalate", [MakeInlineStatement(resource)]);
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task AttachInlinePolicy_Should_ForbidCrossTenantResource()
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var cmd = new AttachInlinePolicyCommand(target.Id, "CrossTenant", [MakeInlineStatement($"az:course:{TenantB}:*")]);
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public async Task AttachInlinePolicy_Should_Succeed_WhenSameTenantAndWithinScope()
    {
        var target = MakePrincipal(TenantA, $"az:course:{TenantA}:*");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var cmd = new AttachInlinePolicyCommand(target.Id, "Valid", [MakeInlineStatement($"az:course:{TenantA}:courses/course/123")]);
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Update(target);
    }

    [Theory]
    [InlineData("identity:ManagePolicies")]
    [InlineData("tenants:Manage")]
    [InlineData("tenants:List")]
    [InlineData("payments:IssueRefund")]
    [InlineData("*")]
    [InlineData("identity:*")]
    [InlineData("tenants:*")]
    public async Task AttachInlinePolicy_Should_ForbidPlatformAction_ForTenantCaller(string action)
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var statement = PolicyStatement.Create(
            "Sid1",
            [action],
            true,
            [ResourcePattern.Create($"az:*:{TenantA}:*").Value]).Value;

        var result = await handler.Handle(
            new AttachInlinePolicyCommand(target.Id, "EscalateAction", [statement]),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Identity.Policy.PlatformNotAllowed");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task AttachInlinePolicy_Should_AllowPlatformAction_ForPlatformCaller()
    {
        SetCallerScope(ResourcePattern.All.Value);
        var target = MakePrincipal(TenantA, ResourcePattern.All.Value);
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var statement = PolicyStatement.Create(
            "Sid1",
            [Permissions.Identity.ManagePolicies.Name],
            true,
            [ResourcePattern.Create("az:platform:global:platform/root").Value]).Value;

        var result = await handler.Handle(
            new AttachInlinePolicyCommand(target.Id, "PlatformAllow", [statement]),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Update(target);
    }

    [Theory]
    [InlineData("library:*")]
    [InlineData("courses:*")]
    public async Task AttachInlinePolicy_Should_AllowTenantWildcardAction_ForTenantCaller(string action)
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var handler = new AttachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachInlinePolicyCommandHandler>>());

        var statement = PolicyStatement.Create(
            "Sid1",
            [action],
            true,
            [ResourcePattern.Create($"az:*:{TenantA}:*").Value]).Value;

        var result = await handler.Handle(
            new AttachInlinePolicyCommand(target.Id, "TenantWildcard", [statement]),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Update(target);
    }

    // --- DetachInlinePolicy ---

    [Fact]
    public async Task DetachInlinePolicy_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new DetachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider,
            Substitute.For<ILogger<DetachInlinePolicyCommandHandler>>());

        var result = await handler.Handle(new DetachInlinePolicyCommand(other.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task DetachInlinePolicy_Should_ForbidGlobalPrincipalMutation_ForTenantCaller()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new DetachInlinePolicyCommandHandler(
            _principalRepository, _tenantProvider, _authContextProvider,
            Substitute.For<ILogger<DetachInlinePolicyCommandHandler>>());

        var result = await handler.Handle(new DetachInlinePolicyCommand(global.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
    }

    // --- AttachManagedPolicy ---

    [Fact]
    public async Task AttachManagedPolicy_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new AttachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new AttachManagedPolicyCommand(other.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
    }

    [Fact]
    public async Task AttachManagedPolicy_Should_ForbidGlobalPrincipalMutation_ForTenantCaller()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new AttachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new AttachManagedPolicyCommand(global.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
    }

    [Theory]
    [InlineData("TenantsManagerAccess")]
    [InlineData("SuperAdminAccess")]
    [InlineData("PlatformFinanceAccess")]
    [InlineData("AppSupportAccess")]
    public async Task AttachManagedPolicy_Should_ForbidPlatformPolicy_ForTenantCaller(string policyName)
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        var platformPolicy = MakePolicy(policyName, ManagedPolicyClassification.Platform);
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        _managedPolicyRepository.GetById(platformPolicy.Id, Arg.Any<CancellationToken>()).Returns(platformPolicy);

        var handler = new AttachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new AttachManagedPolicyCommand(target.Id, platformPolicy.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Identity.Policy.PlatformNotAllowed");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task AttachManagedPolicy_Should_Succeed_WhenTenantCallerAttachesTenantAssignablePolicy()
    {
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*");
        var teacherPolicy = MakePolicy("TeacherAccess", ManagedPolicyClassification.TenantAssignable);
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        _managedPolicyRepository.GetById(teacherPolicy.Id, Arg.Any<CancellationToken>()).Returns(teacherPolicy);

        var handler = new AttachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new AttachManagedPolicyCommand(target.Id, teacherPolicy.Id), CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Update(target);
    }

    [Fact]
    public async Task AttachManagedPolicy_Should_Succeed_WhenPlatformCallerAttachesPlatformPolicy()
    {
        SetCallerScope(ResourcePattern.All.Value);
        var target = MakePrincipal(TenantA, ResourcePattern.All.Value);
        var platformPolicy = MakePolicy("TenantsManagerAccess", ManagedPolicyClassification.Platform);
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        _managedPolicyRepository.GetById(platformPolicy.Id, Arg.Any<CancellationToken>()).Returns(platformPolicy);

        var handler = new AttachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<AttachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new AttachManagedPolicyCommand(target.Id, platformPolicy.Id), CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Update(target);
    }

    // --- DetachManagedPolicy ---

    [Fact]
    public async Task DetachManagedPolicy_Should_ReturnNotFound_WhenCrossTenant()
    {
        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*");
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);
        var handler = new DetachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider,
            Substitute.For<ILogger<DetachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new DetachManagedPolicyCommand(other.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        result.FirstError.Code.Should().Be("Principal.NotFound");
        await _managedPolicyRepository.DidNotReceive().RemovePolicyFromPrincipal(Arg.Any<Guid>(), Arg.Any<Guid>());
    }

    [Fact]
    public async Task DetachManagedPolicy_Should_ForbidGlobalPrincipalMutation_ForTenantCaller()
    {
        var global = MakePrincipal(Guid.Empty, null, PrincipalType.Role);
        _principalRepository.GetById(global.Id, Arg.Any<CancellationToken>()).Returns(global);
        var handler = new DetachManagedPolicyCommandHandler(
            _managedPolicyRepository, _principalRepository, _tenantProvider, _authContextProvider,
            Substitute.For<ILogger<DetachManagedPolicyCommandHandler>>());

        var result = await handler.Handle(new DetachManagedPolicyCommand(global.Id, Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
    }

    // --- CreatePrincipal ---

    [Theory]
    [InlineData("az:*:*:*")]
    [InlineData("az:platform:global:platform/root")]
    public async Task CreatePrincipal_Should_ForbidGlobalOrWildcardScope_ForTenantCaller(string targetScope)
    {
        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var cmd = new CreatePrincipalCommand("escalated", "Password123!", "User", targetScope, "Escalated");
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        _principalRepository.DidNotReceive().Add(Arg.Any<Principal>());
    }

    [Fact]
    public async Task CreatePrincipal_Should_ForbidCrossTenantScope_ForTenantCaller()
    {
        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var cmd = new CreatePrincipalCommand("cross", "Password123!", "User", $"az:*:{TenantB}:*", "Cross Tenant");
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        _principalRepository.DidNotReceive().Add(Arg.Any<Principal>());
    }

    [Fact]
    public async Task CreatePrincipal_Should_Succeed_WhenSameTenantScopedUser()
    {
        _principalRepository.Any(Arg.Any<System.Linq.Expressions.Expression<Func<Principal, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var cmd = new CreatePrincipalCommand("teacher1", "Password123!", "User", $"az:*:{TenantA}:*", "Teacher One");
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Add(Arg.Any<Principal>());
    }

    [Fact]
    public async Task CreatePrincipal_Should_Succeed_WhenPlatformCallerCreatesWildcardPrincipal()
    {
        SetCallerScope(ResourcePattern.All.Value);
        _principalRepository.Any(Arg.Any<System.Linq.Expressions.Expression<Func<Principal, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var cmd = new CreatePrincipalCommand("ops", "Password123!", "User", ResourcePattern.All.Value, "Ops");
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeFalse();
        _principalRepository.Received(1).Add(Arg.Any<Principal>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreatePrincipal_Should_RejectUserWithNullOrEmptyScope(string? scope)
    {
        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var cmd = new CreatePrincipalCommand("noscope", "Password123!", "User", scope, "No Scope");
        var result = await handler.Handle(cmd, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        _principalRepository.DidNotReceive().Add(Arg.Any<Principal>());
    }

    [Fact]
    public async Task CreatePrincipal_Should_RejectWithoutAdding_WhenManagedPolicyMissingOrPlatformOrInlineEscalates()
    {
        var missingId = Guid.NewGuid();
        var platformPolicy = MakePolicy("SuperAdminAccess", ManagedPolicyClassification.Platform);
        var tenantPolicy = MakePolicy("TeacherAccess", ManagedPolicyClassification.TenantAssignable);
        _managedPolicyRepository.GetById(missingId, Arg.Any<CancellationToken>()).Returns((ManagedPolicy?)null);
        _managedPolicyRepository.GetById(platformPolicy.Id, Arg.Any<CancellationToken>()).Returns(platformPolicy);
        _managedPolicyRepository.GetById(tenantPolicy.Id, Arg.Any<CancellationToken>()).Returns(tenantPolicy);

        var handler = new CreatePrincipalCommandHandler(
            _principalRepository, _managedPolicyRepository, _tenantProvider, _passwordHasher, _authContextProvider, _evaluatorResolver,
            Substitute.For<ILogger<CreatePrincipalCommandHandler>>());

        var missingResult = await handler.Handle(
            new CreatePrincipalCommand("u1", "Password123!", "User", $"az:*:{TenantA}:*", "U1", [tenantPolicy.Id, missingId]),
            CancellationToken.None);
        missingResult.FirstError.Type.Should().Be(ErrorType.NotFound);

        var platformResult = await handler.Handle(
            new CreatePrincipalCommand("u2", "Password123!", "User", $"az:*:{TenantA}:*", "U2", [tenantPolicy.Id, platformPolicy.Id]),
            CancellationToken.None);
        platformResult.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var inlineEscalateResult = await handler.Handle(
            new CreatePrincipalCommand(
                "u3",
                "Password123!",
                "User",
                $"az:*:{TenantA}:*",
                "U3",
                [tenantPolicy.Id],
                [new InlinePolicyInput("Bad", [MakeInlineStatement($"az:*:{TenantB}:*")])]),
            CancellationToken.None);
        inlineEscalateResult.FirstError.Type.Should().Be(ErrorType.Forbidden);

        _principalRepository.DidNotReceive().Add(Arg.Any<Principal>());
    }
}
