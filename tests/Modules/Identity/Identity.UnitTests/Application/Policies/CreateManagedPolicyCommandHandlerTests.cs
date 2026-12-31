using AlphaZero.Modules.Identity.Application.Policies.Commands.CreateManagedPolicy;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Linq.Expressions;

namespace Identity.UnitTests.Application.Policies;

public class CreateManagedPolicyCommandHandlerTests
{
    private readonly IManagedPolicyRepository _repo = Substitute.For<IManagedPolicyRepository>();
    private readonly CreateManagedPolicyCommandHandler _handler;

    public CreateManagedPolicyCommandHandlerTests()
    {
        _repo.Any(Arg.Any<Expression<Func<ManagedPolicy, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _handler = new CreateManagedPolicyCommandHandler(
            _repo,
            NullLogger<CreateManagedPolicyCommandHandler>.Instance);
    }

    [Fact]
    public async Task Handle_DefaultsClassificationToTenantAssignable_ForTenantActions()
    {
        ManagedPolicy? captured = null;
        _repo.When(r => r.Add(Arg.Any<ManagedPolicy>())).Do(ci => captured = ci.Arg<ManagedPolicy>());

        var command = new CreateManagedPolicyCommand(
            "CustomCourseViewer",
            [new ManagedPolicyStatement("AllowView", ["courses:View"], true)]);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        captured.Should().NotBeNull();
        captured!.Classification.Should().Be(ManagedPolicyClassification.TenantAssignable);
    }

    [Theory]
    [InlineData("tenants:Manage")]
    [InlineData("tenants:*")]
    [InlineData("identity:ManagePolicies")]
    [InlineData("*")]
    [InlineData("*:*")]
    public async Task Handle_TenantAssignableWithPlatformActionOrWildcard_ReturnsValidationError(string action)
    {
        var command = new CreateManagedPolicyCommand(
            "BadTenantPolicy",
            [new ManagedPolicyStatement("AllowPlatform", [action], true)],
            ManagedPolicyClassification.TenantAssignable);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Validation);
        result.FirstError.Code.Should().Be("ManagedPolicy.PlatformActionNotAllowed");
        _repo.DidNotReceive().Add(Arg.Any<ManagedPolicy>());
    }

    [Theory]
    [InlineData("tenants:Manage")]
    [InlineData("*")]
    public async Task Handle_PlatformClassificationWithPlatformAction_Succeeds(string action)
    {
        ManagedPolicy? captured = null;
        _repo.When(r => r.Add(Arg.Any<ManagedPolicy>())).Do(ci => captured = ci.Arg<ManagedPolicy>());

        var command = new CreateManagedPolicyCommand(
            "ValidPlatformPolicy",
            [new ManagedPolicyStatement("AllowPlatform", [action], true)],
            ManagedPolicyClassification.Platform);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        captured.Should().NotBeNull();
        captured!.Classification.Should().Be(ManagedPolicyClassification.Platform);
    }
}
