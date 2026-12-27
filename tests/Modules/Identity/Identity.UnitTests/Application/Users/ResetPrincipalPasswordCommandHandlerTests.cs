using AlphaZero.Modules.Identity.Application.Users.Commands.ResetPrincipalPassword;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Users;

public class ResetPrincipalPasswordCommandHandlerTests
{
    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();
    private static readonly Guid ActorPrincipalId = Guid.NewGuid();
    private static readonly DateTime FixedNow = new(2026, 12, 27, 15, 0, 0, DateTimeKind.Utc);

    private readonly IPrincipalRepository _principalRepository = Substitute.For<IPrincipalRepository>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPasswordHasher _passwordHasher = Substitute.For<IPasswordHasher>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IPermissionEvaluatorResolver _evaluatorResolver =
        new PermissionEvaluatorResolver([new ManagePrincipalsPermissionEvaluator()]);
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly TestLogger<ResetPrincipalPasswordCommandHandler> _logger = new();

    public ResetPrincipalPasswordCommandHandlerTests()
    {
        _tenantProvider.GetTenant().Returns(TenantA);
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("new-hashed-password");
        _clock.Now.Returns(FixedNow);
        SetCallerScope($"az:*:{TenantA}:*");
    }

    private void SetCallerScope(string? scope)
    {
        var context = new PrincipalUserAuthorizationContext
        {
            Id = ActorPrincipalId,
            PrincipalId = ActorPrincipalId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal),
            TenantId = TenantA,
            PrincipalScope = scope
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)context);
    }

    private ResetPrincipalPasswordCommandHandler CreateHandler() => new(
        _principalRepository,
        _tenantProvider,
        _passwordHasher,
        _authContextProvider,
        _evaluatorResolver,
        _clock,
        _logger);

    private static Principal MakePrincipal(
        Guid tenantId,
        string? scope,
        PrincipalType type = PrincipalType.User,
        string passwordHash = "old-hash") =>
        Principal.Create(Guid.NewGuid(), "user-" + Guid.NewGuid().ToString("N")[..6], passwordHash, "Test User", type, scope, tenantId).Value;

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("short")]
    [InlineData("1234567")]
    public void Validator_Should_RejectEmptyOrShortPassword(string password)
    {
        var validator = new ResetPrincipalPasswordCommandValidator();
        var result = validator.Validate(new ResetPrincipalPasswordCommand(Guid.NewGuid(), password));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(ResetPrincipalPasswordCommand.NewPassword));
    }

    [Fact]
    public void Validator_Should_AcceptValidRequest()
    {
        var validator = new ResetPrincipalPasswordCommandValidator();
        var result = validator.Validate(new ResetPrincipalPasswordCommand(Guid.NewGuid(), "ValidPass1!"));

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_Should_ResetPasswordAndEmitAuditWithoutPassword_ForLocalUserPrincipal()
    {
        const string newPassword = "SuperSecretNewPassword123!";
        var target = MakePrincipal(TenantA, $"az:*:{TenantA}:*", PrincipalType.User, "old-hash");
        _principalRepository.GetById(target.Id, Arg.Any<CancellationToken>()).Returns(target);

        var result = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(target.Id, newPassword),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        target.PasswordHash.Should().Be("new-hashed-password");
        _passwordHasher.Received(1).HashPassword(newPassword);
        _principalRepository.Received(1).Update(target);

        _logger.Entries.Should().ContainSingle();
        var message = _logger.Entries[0];
        message.Should().Contain(ActorPrincipalId.ToString());
        message.Should().Contain(target.Id.ToString());
        message.Should().Contain(FixedNow.ToString("O"));
        message.Should().NotContain(newPassword);
        message.Should().NotContain("new-hashed-password");
    }

    [Fact]
    public async Task Handle_Should_ReturnUnauthorized_WhenTenantMissing()
    {
        _tenantProvider.GetTenant().Returns((Guid?)null);

        var result = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(Guid.NewGuid(), "ValidPass1!"),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenPrincipalMissingOrCrossTenant()
    {
        var unknownId = Guid.NewGuid();
        _principalRepository.GetById(unknownId, Arg.Any<CancellationToken>()).Returns((Principal?)null);

        var missingResult = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(unknownId, "ValidPass1!"),
            CancellationToken.None);
        missingResult.IsError.Should().BeTrue();
        missingResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        missingResult.FirstError.Code.Should().Be("Principal.NotFound");

        var other = MakePrincipal(TenantB, $"az:*:{TenantB}:*", PrincipalType.User);
        _principalRepository.GetById(other.Id, Arg.Any<CancellationToken>()).Returns(other);

        var crossTenantResult = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(other.Id, "ValidPass1!"),
            CancellationToken.None);
        crossTenantResult.IsError.Should().BeTrue();
        crossTenantResult.FirstError.Type.Should().Be(ErrorType.NotFound);
        crossTenantResult.FirstError.Code.Should().Be("Principal.NotFound");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task Handle_Should_ReturnConflict_WhenPrincipalIsRoleOrManaged()
    {
        var rolePrincipal = MakePrincipal(TenantA, $"az:*:{TenantA}:*", PrincipalType.Role);
        _principalRepository.GetById(rolePrincipal.Id, Arg.Any<CancellationToken>()).Returns(rolePrincipal);

        var roleResult = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(rolePrincipal.Id, "ValidPass1!"),
            CancellationToken.None);
        roleResult.IsError.Should().BeTrue();
        roleResult.FirstError.Type.Should().Be(ErrorType.Conflict);
        roleResult.FirstError.Code.Should().Be("Principal.ManagedOrRole");

        var managedUser = MakePrincipal(TenantA, null, PrincipalType.User);
        _principalRepository.GetById(managedUser.Id, Arg.Any<CancellationToken>()).Returns(managedUser);

        var managedResult = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(managedUser.Id, "ValidPass1!"),
            CancellationToken.None);
        managedResult.IsError.Should().BeTrue();
        managedResult.FirstError.Type.Should().Be(ErrorType.Conflict);
        managedResult.FirstError.Code.Should().Be("Principal.ManagedOrRole");

        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenTargetExceedsCallerScope()
    {
        SetCallerScope($"az:course:{TenantA}:*");
        var broaderTarget = MakePrincipal(TenantA, $"az:*:{TenantA}:*", PrincipalType.User);
        _principalRepository.GetById(broaderTarget.Id, Arg.Any<CancellationToken>()).Returns(broaderTarget);

        var result = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(broaderTarget.Id, "ValidPass1!"),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Identity.Scope.Exceeded");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenTenantCallerTargetsGlobalPrincipal()
    {
        var globalUser = MakePrincipal(Guid.Empty, ResourcePattern.All.Value, PrincipalType.User);
        _principalRepository.GetById(globalUser.Id, Arg.Any<CancellationToken>()).Returns(globalUser);

        var result = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(globalUser.Id, "ValidPass1!"),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
        _principalRepository.DidNotReceive().Update(Arg.Any<Principal>());
    }

    [Fact]
    public async Task Handle_Should_Succeed_WhenPlatformCallerResetsTenantUserPassword()
    {
        SetCallerScope(ResourcePattern.All.Value);
        var tenantUser = MakePrincipal(TenantA, $"az:*:{TenantA}:*", PrincipalType.User);
        _principalRepository.GetById(tenantUser.Id, Arg.Any<CancellationToken>()).Returns(tenantUser);

        var result = await CreateHandler().Handle(
            new ResetPrincipalPasswordCommand(tenantUser.Id, "PlatformReset123!"),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        tenantUser.PasswordHash.Should().Be("new-hashed-password");
        _principalRepository.Received(1).Update(tenantUser);
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(formatter(state, exception));
        }
    }
}
