using System.Text.Json;
using AlphaZero.Modules.Library.Application.AccessCodes.SellCode;
using AlphaZero.Modules.Library.Domain;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Library.UnitTests.Application.AccessCodes;

public class SellCodeCommandHandlerTests
{
    private readonly IAccessCodeRepository _accessCodeRepository;
    private readonly ISaleRecordRepository _saleRecordRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly ICurrentTenantUserRepository _currentUserRepository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly IAuthorizationContextProvider _authContextProvider;
    private readonly ILogger<SellCodeCommandHandler> _logger;
    private readonly SellCodeCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid LibraryId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    public SellCodeCommandHandlerTests()
    {
        _accessCodeRepository = Substitute.For<IAccessCodeRepository>();
        _saleRecordRepository = Substitute.For<ISaleRecordRepository>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _currentUserRepository = Substitute.For<ICurrentTenantUserRepository>();
        _passwordHasher = Substitute.For<IPasswordHasher>();
        _policyEvaluatorService = Substitute.For<IPolicyEvaluatorService>();
        _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
        _logger = Substitute.For<ILogger<SellCodeCommandHandler>>();

        _policyEvaluatorService.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Task.FromResult<ErrorOr<Success>>(Result.Success));
        _authContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(new AuthorizationContext { AuthenticationMethod = "TenantUser", TenantId = TenantId });

        _handler = new SellCodeCommandHandler(
            _accessCodeRepository,
            _saleRecordRepository,
            _tenantProvider,
            _currentUserRepository,
            _passwordHasher,
            _logger,
            new ResourceAuthorizationService(_authContextProvider, _policyEvaluatorService));
    }

    [Fact]
    public async Task Handle_Should_SellCode_WhenValid_AndSnapshotFaceValueAndCurrency()
    {
        // Arrange
        var rawCode = "SOLD-123";
        var hash = "hashed-code";
        var metadata = JsonDocument.Parse("{\"FaceValue\": 75.50, \"Currency\": \"EUR\"}");
        var targetArn = ResourceArn.Create("az:course:tenant:courses/course/101").Value;

        var code = AccessCode.Mint(hash, TenantId, LibraryId, "strategy", targetArn, metadata);
        code.Distribute();
        code.PopDomainEvents();

        _passwordHasher.HashPassword(rawCode).Returns(hash);
        _accessCodeRepository.GetByHashForUpdateAsync(hash, Arg.Any<CancellationToken>()).Returns(code);
        _accessCodeRepository.UpdateAsync(code, Arg.Any<CancellationToken>()).Returns(Result.Success);
        _saleRecordRepository.ExistsForCodeAsync(code.Id, Arg.Any<CancellationToken>()).Returns(false);
        _tenantProvider.GetTenant().Returns(TenantId);
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));

        var command = new SellCodeCommand(rawCode, LibraryId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.AccessCodeId.Should().Be(code.Id);
        result.Value.LibraryId.Should().Be(LibraryId);
        result.Value.Price.Should().Be(75.50m);
        result.Value.Currency.Should().Be("EUR");

        code.Status.Should().Be(AccessCodeStatus.Sold);
        await _saleRecordRepository.Received(1).AddAsync(
            Arg.Is<SaleRecord>(s =>
                s.AccessCodeId == code.Id &&
                s.LibraryId == LibraryId &&
                s.Price == 75.50m &&
                s.Currency == "EUR" &&
                s.SoldByUserId == UserId),
            Arg.Any<CancellationToken>());
        await _accessCodeRepository.Received(1).UpdateAsync(code, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnUnauthorized_WhenUserNotAuthenticated()
    {
        // Arrange
        _currentUserRepository.GetCurrentUser().Returns((TenantUserDTO?)null);
        var command = new SellCodeCommand("RAW-CODE");

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("User.Unauthenticated");
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenCodeDoesNotExist()
    {
        // Arrange
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("missing-hash");
        _accessCodeRepository.GetByHashForUpdateAsync("missing-hash", Arg.Any<CancellationToken>()).Returns((AccessCode?)null);

        var command = new SellCodeCommand("MISSING-CODE");

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("AccessCode.NotFound");
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenTenantMismatch()
    {
        // Arrange
        var targetArn = ResourceArn.Create("az:course:tenant:courses/course/101").Value;
        var code = AccessCode.Mint("h", TenantId, LibraryId, "strategy", targetArn, JsonDocument.Parse("{}"));
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("h");
        _accessCodeRepository.GetByHashForUpdateAsync("h", Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(Guid.NewGuid()); // Foreign tenant

        var command = new SellCodeCommand("CODE");

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("AccessCode.TenantMismatch");
    }

    [Fact]
    public async Task Handle_Should_ReturnConflict_WhenCodeIsMintedAndNotDistributed()
    {
        // Arrange
        var targetArn = ResourceArn.Create("az:course:tenant:courses/course/101").Value;
        var code = AccessCode.Mint("h", TenantId, LibraryId, "strategy", targetArn, JsonDocument.Parse("{}"));
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("h");
        _accessCodeRepository.GetByHashForUpdateAsync("h", Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(TenantId);

        var command = new SellCodeCommand("CODE", LibraryId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("AccessCode.InvalidStatus");
        code.Status.Should().Be(AccessCodeStatus.Minted);
    }

    [Fact]
    public async Task Handle_Should_ReturnConflict_WhenCodeIsAlreadySold()
    {
        // Arrange
        var targetArn = ResourceArn.Create("az:course:tenant:courses/course/101").Value;
        var code = AccessCode.Mint("h", TenantId, LibraryId, "strategy", targetArn, JsonDocument.Parse("{}"));
        code.Distribute();
        code.Sell(LibraryId, UserId, 10m, "USD");
        code.PopDomainEvents();

        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));
        _passwordHasher.HashPassword(Arg.Any<string>()).Returns("h");
        _accessCodeRepository.GetByHashForUpdateAsync("h", Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(TenantId);
        _saleRecordRepository.ExistsForCodeAsync(code.Id, Arg.Any<CancellationToken>()).Returns(true);

        var command = new SellCodeCommand("CODE", LibraryId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("AccessCode.AlreadySold");
    }

    [Fact]
    public async Task Handle_Should_ReEvaluatePermission_AgainstOwningLibrary_AndReturnForbidden_WhenMismatch()
    {
        // Arrange
        var libraryA = Guid.NewGuid();
        var libraryB = Guid.NewGuid();
        var targetArn = ResourceArn.Create($"az:course:{TenantId}:courses/course/101").Value;
        var code = AccessCode.Mint("h", TenantId, libraryB, "strategy", targetArn, JsonDocument.Parse("{\"FaceValue\": 25}"));
        code.Distribute();
        code.PopDomainEvents();

        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Worker"));
        _passwordHasher.HashPassword("CODE-B").Returns("h");
        _accessCodeRepository.GetByHashForUpdateAsync("h", Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(TenantId);

        _policyEvaluatorService.Authorize(Arg.Is<AuthorizationContext>(ctx =>
                ctx.RequiredPermission == Permissions.Library.SellCodes.Name &&
                ctx.ResourceType == "library" &&
                ctx.ResourcePath == $"libraries/library/{libraryB}"))
            .Returns(Error.Forbidden("Access.Denied", "Worker lacks permission for Library B"));

        // Worker attempts to sell Library B's code while passing LibraryId = A
        var command = new SellCodeCommand("CODE-B", libraryA);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        await _saleRecordRepository.DidNotReceive().AddAsync(Arg.Any<SaleRecord>(), Arg.Any<CancellationToken>());
        await _policyEvaluatorService.Received(1).Authorize(Arg.Is<AuthorizationContext>(ctx =>
            ctx.RequiredPermission == Permissions.Library.SellCodes.Name &&
            ctx.TenantId == TenantId &&
            ctx.ResourceType == "library" &&
            ctx.ResourcePath == $"libraries/library/{libraryB}"));
    }

    [Fact]
    public async Task Handle_Should_ReEvaluatePermission_AgainstTenant_ForUnassignedAdminCode()
    {
        // Arrange
        var libraryA = Guid.NewGuid();
        var targetArn = ResourceArn.Create($"az:course:{TenantId}:courses/course/101").Value;
        var code = AccessCode.Mint("h", TenantId, null, "strategy", targetArn, JsonDocument.Parse("{\"FaceValue\": 25}"));
        code.Distribute();
        code.PopDomainEvents();

        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Worker"));
        _passwordHasher.HashPassword("ADM-CODE").Returns("h");
        _accessCodeRepository.GetByHashForUpdateAsync("h", Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(TenantId);

        _policyEvaluatorService.Authorize(Arg.Is<AuthorizationContext>(ctx =>
                ctx.RequiredPermission == Permissions.Library.SellCodes.Name &&
                ctx.ResourceType == "tenant" &&
                ctx.ResourcePath == $"tenants/tenant/{TenantId}"))
            .Returns(Error.Forbidden("Access.Denied", "Requires tenant-level SellCodes"));

        var command = new SellCodeCommand("ADM-CODE", libraryA);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        await _saleRecordRepository.DidNotReceive().AddAsync(Arg.Any<SaleRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_AllowLateSale_OnRedeemedCode_WithoutExistingSaleRecord()
    {
        // Arrange
        var rawCode = "REDEEMED-LATE-1";
        var hash = "hashed-late";
        var metadata = JsonDocument.Parse("{\"FaceValue\": 45.00, \"Currency\": \"USD\"}");
        var targetArn = ResourceArn.Create($"az:course:{TenantId}:courses/course/101").Value;

        var code = AccessCode.Mint(hash, TenantId, LibraryId, "strategy", targetArn, metadata);
        code.Distribute();
        code.Redeem(Guid.NewGuid());
        code.PopDomainEvents();

        _passwordHasher.HashPassword(rawCode).Returns(hash);
        _accessCodeRepository.GetByHashForUpdateAsync(hash, Arg.Any<CancellationToken>()).Returns(code);
        _accessCodeRepository.UpdateAsync(code, Arg.Any<CancellationToken>()).Returns(Result.Success);
        _saleRecordRepository.ExistsForCodeAsync(code.Id, Arg.Any<CancellationToken>()).Returns(false);
        _tenantProvider.GetTenant().Returns(TenantId);
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));

        var command = new SellCodeCommand(rawCode, LibraryId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.AccessCodeId.Should().Be(code.Id);
        result.Value.LibraryId.Should().Be(LibraryId);
        result.Value.Price.Should().Be(45.00m);
        code.Status.Should().Be(AccessCodeStatus.Redeemed);
        await _saleRecordRepository.Received(1).AddAsync(
            Arg.Is<SaleRecord>(s => s.AccessCodeId == code.Id && s.LibraryId == LibraryId && s.Price == 45.00m),
            Arg.Any<CancellationToken>());
        await _accessCodeRepository.Received(1).UpdateAsync(code, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnAlreadySold_WhenSecondLateSaleAttempted_OnRedeemedCode()
    {
        // Arrange
        var rawCode = "REDEEMED-LATE-2";
        var hash = "hashed-late-2";
        var targetArn = ResourceArn.Create($"az:course:{TenantId}:courses/course/101").Value;

        var code = AccessCode.Mint(hash, TenantId, LibraryId, "strategy", targetArn, JsonDocument.Parse("{\"FaceValue\": 45}"));
        code.Distribute();
        code.Redeem(Guid.NewGuid());
        code.PopDomainEvents();

        _passwordHasher.HashPassword(rawCode).Returns(hash);
        _accessCodeRepository.GetByHashForUpdateAsync(hash, Arg.Any<CancellationToken>()).Returns(code);
        _saleRecordRepository.ExistsForCodeAsync(code.Id, Arg.Any<CancellationToken>()).Returns(true);
        _tenantProvider.GetTenant().Returns(TenantId);
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));

        var command = new SellCodeCommand(rawCode, LibraryId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("AccessCode.AlreadySold");
        await _saleRecordRepository.DidNotReceive().AddAsync(Arg.Any<SaleRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WhenAuthorizationContextMissing_Should_FailClosedWithUnauthorized()
    {
        var rawCode = "NO-CTX";
        var hash = "hashed-no-ctx";
        var targetArn = ResourceArn.Create($"az:course:{TenantId}:courses/course/101").Value;
        var code = AccessCode.Mint(hash, TenantId, LibraryId, "strategy", targetArn, JsonDocument.Parse("{\"FaceValue\": 25}"));
        code.Distribute();
        code.PopDomainEvents();

        _passwordHasher.HashPassword(rawCode).Returns(hash);
        _accessCodeRepository.GetByHashForUpdateAsync(hash, Arg.Any<CancellationToken>()).Returns(code);
        _tenantProvider.GetTenant().Returns(TenantId);
        _currentUserRepository.GetCurrentUser().Returns(new TenantUserDTO(UserId, Guid.NewGuid().ToString(), "Seller"));
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns((AuthorizationContext?)null);

        var result = await _handler.Handle(new SellCodeCommand(rawCode, LibraryId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Auth.Unauthenticated");
        await _policyEvaluatorService.DidNotReceive().Authorize(Arg.Any<AuthorizationContext>());
        await _saleRecordRepository.DidNotReceive().AddAsync(Arg.Any<SaleRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Constructor_Should_RequireResourceAuthorizationService()
    {
        var ctor = typeof(SellCodeCommandHandler).GetConstructors().Single();
        var param = ctor.GetParameters().Single(p => p.ParameterType == typeof(ResourceAuthorizationService));

        param.IsOptional.Should().BeFalse();
        param.HasDefaultValue.Should().BeFalse();
        new System.Reflection.NullabilityInfoContext().Create(param).ReadState
            .Should().Be(System.Reflection.NullabilityState.NotNull);
    }
}
