using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Identity.UnitTests.Domain.Services;

public class PermissionEvaluatorTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid CourseId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    [Fact]
    public void Resolver_WhenNoEvaluatorRegisteredForPermission_ReturnsNullAndAllows()
    {
        var services = new ServiceCollection();
        services.AddScoped<IPermissionEvaluator, ManagePrincipalsPermissionEvaluator>();
        services.AddScoped<IPermissionEvaluatorResolver, PermissionEvaluatorResolver>();

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IPermissionEvaluatorResolver>();

        resolver.Resolve("courses:View").Should().BeNull();

        var result = resolver.EvaluateIfRegistered(new PermissionEvaluationRequest(
            Permission: "courses:View",
            CallerScope: ResourcePattern.Create($"az:*:{TenantA}:*").Value,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.All));

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public void Resolver_DynamicallyResolvesManagePrincipalsEvaluator()
    {
        var services = new ServiceCollection();
        services.AddScoped<IPermissionEvaluator, ManagePrincipalsPermissionEvaluator>();
        services.AddScoped<IPermissionEvaluatorResolver, PermissionEvaluatorResolver>();

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IPermissionEvaluatorResolver>();

        var evaluator = resolver.Resolve(Permissions.Identity.ManagePrincipals.Name);
        evaluator.Should().NotBeNull();
        evaluator.Should().BeOfType<ManagePrincipalsPermissionEvaluator>();
    }

    [Theory]
    [InlineData("az:*:*:*")]
    [InlineData("az:platform:global:platform/root")]
    [InlineData("az:tenant:global:root")]
    [InlineData("az:course:*:*")]
    [InlineData("az:*:bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:*")]
    [InlineData("az:course:bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:courses/course/*")]
    public void ManagePrincipalsEvaluator_TenantScopedCreator_RejectsEscalatedOrCrossTenantScopes(string targetScopeStr)
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:*:{TenantA}:*").Value;
        var targetScope = ResourcePattern.Create(targetScopeStr).Value;

        var result = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: targetScope));

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ManagePrincipalsEvaluator_TenantScopedCreator_RejectsPlatformPolicy()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:*:{TenantA}:*").Value;

        var result = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            IsPlatformPolicy: true));

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ManagePrincipalsEvaluator_SubResourceScopedCreator_RejectsBroaderPathAndService()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:course:{TenantA}:courses/course/{CourseId}/*").Value;

        var broaderPath = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:course:{TenantA}:*").Value));

        broaderPath.IsError.Should().BeTrue();
        broaderPath.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var broaderService = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:*:{TenantA}:courses/course/{CourseId}/*").Value));

        broaderService.IsError.Should().BeTrue();
        broaderService.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ManagePrincipalsEvaluator_RejectsNullCallerScope()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();

        var result = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: null,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:*:{TenantA}:*").Value));

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ManagePrincipalsEvaluator_AllowsSameOrNarrowerScopeWithinTenant()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:*:{TenantA}:*").Value;

        var sameScope = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:*:{TenantA}:*").Value));
        sameScope.IsError.Should().BeFalse();

        var narrowerScope = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:course:{TenantA}:courses/course/{CourseId}/*").Value));
        narrowerScope.IsError.Should().BeFalse();
    }

    [Fact]
    public void ManagePrincipalsEvaluator_PlatformWildcardCaller_AllowsAnyScopeAndPlatformPolicy()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();

        var result = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: ResourcePattern.All,
            CallerTenantId: null,
            TargetScope: ResourcePattern.Create($"az:*:{TenantB}:*").Value,
            IsPlatformPolicy: true));

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public void ManagePrincipalsEvaluator_ValidatesTargetResourcesList()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:*:{TenantA}:*").Value;

        var result = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetResources:
            [
                ResourcePattern.Create($"az:course:{TenantA}:courses/course/{CourseId}").Value,
                ResourcePattern.Create($"az:course:{TenantB}:courses/course/{CourseId}").Value
            ]));

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public void ManagePrincipalsEvaluator_ModulePrefixedScope_AllowsChildAndRejectsSiblingOrUnprefixed()
    {
        var evaluator = new ManagePrincipalsPermissionEvaluator();
        var callerScope = ResourcePattern.Create($"az:*:{TenantA}:courses/course/{CourseId}/*").Value;

        var child = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create(ResourceArn.ForSection(TenantA, CourseId, Guid.NewGuid()).Value).Value));
        child.IsError.Should().BeFalse();

        var sibling = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create(ResourceArn.ForCourse(TenantA, Guid.NewGuid()).Value).Value));
        sibling.IsError.Should().BeTrue();

        var unprefixed = evaluator.Evaluate(new PermissionEvaluationRequest(
            Permission: Permissions.Identity.ManagePrincipals.Name,
            CallerScope: callerScope,
            CallerTenantId: TenantA,
            TargetScope: ResourcePattern.Create($"az:course:{TenantA}:course/{CourseId}/*").Value));
        unprefixed.IsError.Should().BeTrue();
    }
}
