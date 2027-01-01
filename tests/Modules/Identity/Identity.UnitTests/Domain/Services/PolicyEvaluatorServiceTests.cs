using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using Microsoft.Extensions.Caching.Hybrid;
using ErrorOr;
using FluentAssertions;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Domain.Services;

public class PolicyEvaluatorServiceTests
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantUserPrincipalAssignmentRepository _assignmentRepository;
    private readonly IRepository<TenantUser> _userRepository;
    private readonly PolicyEvaluatorService _evaluator;
    
    private static readonly Guid TenantId = Guid.NewGuid();

    public PolicyEvaluatorServiceTests()
    {
        _principalRepository = Substitute.For<IPrincipalRepository>();
        _assignmentRepository = Substitute.For<ITenantUserPrincipalAssignmentRepository>();
        _userRepository = Substitute.For<IRepository<TenantUser>>();
        var conditionRepository = Substitute.For<IConditionRepository>();
        var operationEvaluators = Enumerable.Empty<IOperationEvaluator>();
        var conditionEvaluator = new ConditionEvaluatorService(conditionRepository, operationEvaluators);
        var evaluationEngine = new PolicyEvaluationEngine(conditionEvaluator);

        var strategies = new List<IAuthorizationStrategy>
        {
            new TenantUserAuthorizationStrategy(_assignmentRepository, evaluationEngine),
            new PrincipalUserAuthorizationStrategy(_principalRepository, evaluationEngine)
        };

        _evaluator = new PolicyEvaluatorService(strategies);
    }

    [Fact]
    public async Task Authorize_TenantUser_Should_Succeed_WhenValidAssignmentExists()
    {
        // Arrange
        var user = TenantUser.Create(TenantId, "sub-1", "Ali").Value;
        _userRepository.GetById(user.Id).Returns(Task.FromResult<TenantUser?>(user));

        var principal = Principal.Create(Guid.NewGuid(), "student-role", "hash", "Student", PrincipalType.Role, null, TenantId).Value;
        
        var managedPolicy = new ManagedPolicy(Guid.NewGuid(), "View", new() 
        { 
            ManagedPolicyStatement.Create("S1", new() { "courses:View" }, true).Value
        });
        
        principal.AddPolicy(managedPolicy);

        var assignment = TenantUserPrincipalAssignment.Create(TenantId, user, principal, $"az:course:{TenantId}:courses/course/101", DateTime.UtcNow).Value;
        
        _assignmentRepository.GetActiveAssignment(user.Id, Arg.Any<string>())
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        // Act
        var result = await _evaluator.Authorize(new AuthorizationContext()
        {
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            Id = user.Id,
            TenantId = TenantId,
            RequiredPermission = "courses:View",
            ResourcePath = "courses/course/101",
            ResourceType = "course"
        });
        // Assert
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_Principal_Should_EvaluateInlinePolicies()
    {
        // Arrange
        var principal = Principal.Create(Guid.NewGuid(), "iam-user-1", "hashed-password", "Custom", PrincipalType.User, "az:*:*:*", TenantId).Value;
        
        var policy = new InlinePolicy(Guid.NewGuid(), "Inline", TenantId);
        policy.AddStatement(PolicyStatement.Create("S1", new() { "video:Stream" }, true, new() { ResourcePattern.All }).Value);
        principal.AddPolicy(policy);

        _principalRepository.GetById(principal.Id).Returns(Task.FromResult<Principal?>(principal));
        var context = new AuthorizationContext()
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = principal.Id,
            TenantId = TenantId,
            RequiredPermission = "video:Stream",
            ResourcePath = "videos/video/123",
            ResourceType = "video"
        };
        // Act
        var result = await _evaluator.Authorize(
            context
            );

        // Assert
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_TenantUser_Should_StillSucceed_WhenAssignedPrincipalIsSoftDeleted()
    {
        // Arrange (ADR 0008): existing assignments keep authorizing after principal soft-delete.
        var user = TenantUser.Create(TenantId, "sub-1", "Ali").Value;
        var principal = Principal.Create(Guid.NewGuid(), "retired-role", "hash", "Retired", PrincipalType.Role, null, TenantId, isDeleted: true).Value;
        var managedPolicy = new ManagedPolicy(Guid.NewGuid(), "View", new()
        {
            ManagedPolicyStatement.Create("S1", new() { "courses:View" }, true).Value
        });
        principal.AddPolicy(managedPolicy);

        var assignment = TenantUserPrincipalAssignment.Create(TenantId, user, principal, $"az:course:{TenantId}:courses/course/101", DateTime.UtcNow).Value;
        _assignmentRepository.GetActiveAssignment(user.Id, Arg.Any<string>())
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        // Act
        var result = await _evaluator.Authorize(new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            Id = user.Id,
            TenantId = TenantId,
            RequiredPermission = "courses:View",
            ResourcePath = "courses/course/101",
            ResourceType = "course"
        });

        // Assert
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_Principal_Should_Deny_WhenPrincipalIsSoftDeleted()
    {
        var principal = Principal.Create(Guid.NewGuid(), "iam-deleted", "hash", "Deleted", PrincipalType.User, "az:*:*:*", TenantId, isDeleted: true).Value;
        var policy = new InlinePolicy(Guid.NewGuid(), "Inline", TenantId);
        policy.AddStatement(PolicyStatement.Create("S1", new() { "video:Stream" }, true, new() { ResourcePattern.All }).Value);
        principal.AddPolicy(policy);

        _principalRepository.GetById(principal.Id).Returns(Task.FromResult<Principal?>(principal));

        var result = await _evaluator.Authorize(new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = principal.Id,
            TenantId = TenantId,
            RequiredPermission = "video:Stream",
            ResourcePath = "videos/video/123",
            ResourceType = "video"
        });

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.Deleted");
    }

    [Fact]
    public async Task Authorize_Principal_Should_AllowAppUrn_ForGlobalPrincipal()
    {
        var globalPrincipal = Principal.Create(
            Guid.NewGuid(), "super-admin", "hash", "SuperAdmin", PrincipalType.User, "az:*:*:*", Guid.Empty).Value;
        var policy = new ManagedPolicy(Guid.NewGuid(), "SuperAdminAccess", new()
        {
            ManagedPolicyStatement.Create("All", new() { "*" }, true).Value
        });
        globalPrincipal.AddPolicy(policy);
        _principalRepository.GetById(globalPrincipal.Id).Returns(Task.FromResult<Principal?>(globalPrincipal));

        var baseContext = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = globalPrincipal.Id,
            TenantId = Guid.Empty
        };
        var context = baseContext.ForResource("tenants:Manage", ResourceArn.AppUrn);

        var result = await _evaluator.Authorize(context);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_Principal_Should_DenyAppUrn_ForTenantScopedPrincipal()
    {
        // Tenant-scoped principal MUST NOT match az:platform:global:platform/root even though caller TenantId is T.
        var tenantPrincipal = Principal.Create(
            Guid.NewGuid(), "tenant-admin", "hash", "TenantAdmin", PrincipalType.User, $"az:*:{TenantId}:*", TenantId).Value;
        var policy = new ManagedPolicy(Guid.NewGuid(), "WildcardTenant", new()
        {
            ManagedPolicyStatement.Create("All", new() { "*" }, true).Value
        });
        tenantPrincipal.AddPolicy(policy);
        _principalRepository.GetById(tenantPrincipal.Id).Returns(Task.FromResult<Principal?>(tenantPrincipal));

        var baseContext = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = tenantPrincipal.Id,
            TenantId = TenantId
        };
        var context = baseContext.ForResource("tenants:Manage", ResourceArn.AppUrn);

        var result = await _evaluator.Authorize(context);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
    }

    [Fact]
    public async Task Authorize_Principal_Should_EvaluateForUser_WithGlobalSegment()
    {
        var userId = Guid.NewGuid();
        var globalPrincipal = Principal.Create(
            Guid.NewGuid(), "support-admin", "hash", "Support", PrincipalType.User, "az:user:global:identity/user/*", Guid.Empty).Value;
        var policy = new ManagedPolicy(Guid.NewGuid(), "UserSupport", new()
        {
            ManagedPolicyStatement.Create("AllowUser", new() { "users:View" }, true).Value
        });
        globalPrincipal.AddPolicy(policy);
        _principalRepository.GetById(globalPrincipal.Id).Returns(Task.FromResult<Principal?>(globalPrincipal));

        var baseContext = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = globalPrincipal.Id,
            TenantId = TenantId // even when caller has a tenant context, ForUser stays global
        };
        var context = baseContext.ForResource("users:View", ResourceArn.ForUser(userId));

        var result = await _evaluator.Authorize(context);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_Principal_Should_AllowForTenant_ForGlobalPrincipal()
    {
        var routeTenantId = Guid.NewGuid();
        var globalPrincipal = Principal.Create(
            Guid.NewGuid(), "tenants-mgr", "hash", "TenantsManager", PrincipalType.User, "az:tenant:*:*", Guid.Empty).Value;
        var policy = new ManagedPolicy(Guid.NewGuid(), "TenantsManagerAccess", new()
        {
            ManagedPolicyStatement.Create("ManageTenants", new() { "tenants:Manage" }, true).Value
        });
        globalPrincipal.AddPolicy(policy);
        _principalRepository.GetById(globalPrincipal.Id).Returns(Task.FromResult<Principal?>(globalPrincipal));

        var baseContext = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = globalPrincipal.Id,
            TenantId = Guid.Empty
        };
        var context = baseContext.ForResource("tenants:Manage", ResourceArn.ForTenant(routeTenantId));

        var result = await _evaluator.Authorize(context);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_TenantUser_Should_EvaluateGlobalAssignment_WithoutDroppingIt()
    {
        var user = TenantUser.Create(TenantId, "sub-global", "GlobalAli").Value;
        var role = Principal.Create(Guid.NewGuid(), "global-role", "hash", "GlobalRole", PrincipalType.Role, null, Guid.Empty).Value;
        var managedPolicy = new ManagedPolicy(Guid.NewGuid(), "PlatformRead", new()
        {
            ManagedPolicyStatement.Create("S1", new() { "users:View" }, true).Value
        });
        role.AddPolicy(managedPolicy);

        var targetUserArn = ResourceArn.ForUser(user.Id);
        var assignment = TenantUserPrincipalAssignment.Create(
            Guid.Empty, user, role, targetUserArn.Value, DateTime.UtcNow).Value;

        _assignmentRepository.GetActiveAssignment(user.Id, targetUserArn.Value)
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        var baseContext = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            Id = user.Id,
            TenantId = Guid.Empty
        };
        var context = baseContext.ForResource("users:View", targetUserArn);

        var result = await _evaluator.Authorize(context);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_TenantUser_Should_Deny_WhenAssignmentIsExpired_EvenWhenPolicyOmitsExpiryCondition()
    {
        // Arrange
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var clock = Substitute.For<IClock>();
        clock.Now.Returns(now);

        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var evaluationEngine = new PolicyEvaluationEngine(conditionEvaluator);
        var strategy = new TenantUserAuthorizationStrategy(_assignmentRepository, evaluationEngine, clock);
        var evaluator = new PolicyEvaluatorService([strategy]);

        var user = TenantUser.Create(TenantId, "sub-exp", "ExpiredAli").Value;
        var principal = Principal.Create(Guid.NewGuid(), "student-role", "hash", "Student", PrincipalType.Role, null, TenantId).Value;
        principal.AddPolicy(new ManagedPolicy(Guid.NewGuid(), "View",
        [
            ManagedPolicyStatement.Create("S1", ["courses:View"], true).Value
        ]));

        var expiredAt = new DateTimeOffset(now.AddMinutes(-1), TimeSpan.Zero);
        var assignment = TenantUserPrincipalAssignment.Create(
            TenantId, user, principal, $"az:course:{TenantId}:courses/course/101", now.AddDays(-1), expiredAt).Value;

        _assignmentRepository.GetActiveAssignment(user.Id, Arg.Any<string>())
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        // Act
        var result = await evaluator.Authorize(new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            Id = user.Id,
            TenantId = TenantId,
            RequiredPermission = "courses:View",
            ResourcePath = "courses/course/101",
            ResourceType = "course"
        });

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Expired");
    }

    [Fact]
    public async Task Evaluate_Should_ReturnExplicitDeny_WhenDenyStatementMatches()
    {
        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var engine = new PolicyEvaluationEngine(conditionEvaluator);
        var targetArn = ResourceArn.ForVideo(TenantId, Guid.NewGuid());
        var statements = new[]
        {
            PolicyStatement.Create("AllowAll", ["video:View"], true, [ResourcePattern.All]).Value,
            PolicyStatement.Create("DenyThis", ["video:View"], false, [ResourcePattern.Create(targetArn.Value).Value]).Value
        };
        var context = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = Guid.NewGuid(),
            TenantId = TenantId
        }.ForResource("video:View", targetArn);

        var result = await engine.Evaluate(statements, context, targetArn);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Access.ExplicitDeny");
    }

    [Fact]
    public async Task Evaluate_Should_ReturnDenied_WhenNoStatementMatches()
    {
        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var engine = new PolicyEvaluationEngine(conditionEvaluator);
        var targetArn = ResourceArn.ForVideo(TenantId, Guid.NewGuid());
        var context = new AuthorizationContext
        {
            AuthenticationMethod = AuthenticationMethod.Principal.ToString(),
            Id = Guid.NewGuid(),
            TenantId = TenantId
        }.ForResource("video:View", targetArn);

        var result = await engine.Evaluate([], context, targetArn);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Access.Denied");
    }
}

public class FakeHybridCache : HybridCache
{
    private readonly Dictionary<string, object> _cache = new();

    public override async ValueTask<T> GetOrCreateAsync<TState, T>(
        string key,
        TState state,
        Func<TState, CancellationToken, ValueTask<T>> factory,
        HybridCacheEntryOptions? options,
        IEnumerable<string>? tags,
        CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(key, out var value))
        {
            return (T)value;
        }

        var newValue = await factory(state, cancellationToken);
        _cache[key] = newValue!;
        return newValue;
    }

    public override ValueTask SetAsync<T>(
        string key,
        T value,
        HybridCacheEntryOptions? options,
        IEnumerable<string>? tags,
        CancellationToken cancellationToken)
    {
        _cache[key] = value!;
        return ValueTask.CompletedTask;
    }

    public override ValueTask RemoveAsync(
        string key,
        CancellationToken cancellationToken)
    {
        _cache.Remove(key);
        return ValueTask.CompletedTask;
    }

    public override ValueTask RemoveByTagAsync(
        string tag,
        CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
