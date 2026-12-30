using AlphaZero.Modules.VideoUploading.Application.Commands.CreatePlaybackSession;
using AlphaZero.Modules.VideoUploading.Application.Queries.GetVideoKey;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace VideoUploading.Tests.Integration;

public class PreRequestHandlerDualAuthorizationTests
{
    private readonly IPlaybackTicketSigner _ticketSigner = Substitute.For<IPlaybackTicketSigner>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly ResourceAuthorizationService _resourceAuthorization;
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _videoId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();

    public PreRequestHandlerDualAuthorizationTests()
    {
        _tenantProvider.GetTenant().Returns(_tenantId);
        _resourceAuthorization = new ResourceAuthorizationService(_authContextProvider, _policyEvaluator);
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldSucceed_WhenValidTicketProvided()
    {
        // Arrange
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var validPayload = new PlaybackTicketPayload(_tenantId, _userId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), "device-1");
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            DeviceId = "device-1",
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };
        string? error = null;

        _ticketSigner.TryVerifyTicket("valid.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = validPayload;
                x[2] = error;
                return true;
            });

        var query = new CreatePlaybackSessionQuery(_videoId, "valid.ticket", _courseId, _itemId);

        // Act
        var result = await handler.PreHandle(query, authContext, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(Arg.Any<AuthorizationContext>());
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketTenantIdMismatched()
    {
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var otherTenantId = Guid.NewGuid();
        var payload = new PlaybackTicketPayload(otherTenantId, _userId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };

        _ticketSigner.TryVerifyTicket("ticket.other.tenant", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x => { x[1] = payload; x[2] = null; return true; });

        var result = await handler.PreHandle(new CreatePlaybackSessionQuery(_videoId, "ticket.other.tenant"), authContext, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.TenantMismatch");
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketUserIdMismatched()
    {
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var otherUserId = Guid.NewGuid();
        var payload = new PlaybackTicketPayload(_tenantId, otherUserId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };

        _ticketSigner.TryVerifyTicket("ticket.other.user", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x => { x[1] = payload; x[2] = null; return true; });

        var result = await handler.PreHandle(new CreatePlaybackSessionQuery(_videoId, "ticket.other.user"), authContext, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.UserMismatch");
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketPresentedAnonymously()
    {
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var payload = new PlaybackTicketPayload(_tenantId, _userId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());

        _ticketSigner.TryVerifyTicket("valid.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x => { x[1] = payload; x[2] = null; return true; });

        var result = await handler.PreHandle(new CreatePlaybackSessionQuery(_videoId, "valid.ticket"), null, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.UserMismatch");
    }

    [Theory]
    [InlineData("device-2")]
    [InlineData("")]
    [InlineData(null)]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketFingerprintMismatched(string? requestDeviceId)
    {
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var payload = new PlaybackTicketPayload(_tenantId, _userId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(), "device-1");
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            DeviceId = requestDeviceId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };

        _ticketSigner.TryVerifyTicket("ticket.fp", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x => { x[1] = payload; x[2] = null; return true; });

        var result = await handler.PreHandle(new CreatePlaybackSessionQuery(_videoId, "ticket.fp"), authContext, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.FingerprintMismatch");
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketIsInvalidOrExpired()
    {
        // Arrange
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        string? error = "Signature mismatch.";

        _ticketSigner.TryVerifyTicket("bad.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = null;
                x[2] = error;
                return false;
            });

        var query = new CreatePlaybackSessionQuery(_videoId, "bad.ticket");

        // Act
        var result = await handler.PreHandle(query, null, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Ticket.InvalidOrExpired");
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFail_WhenTicketVideoIdMismatched()
    {
        // Arrange
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var otherVideoId = Guid.NewGuid();
        var payload = new PlaybackTicketPayload(_tenantId, _userId, otherVideoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());

        _ticketSigner.TryVerifyTicket("ticket.other.video", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = payload;
                x[2] = null;
                return true;
            });

        var query = new CreatePlaybackSessionQuery(_videoId, "ticket.other.video");

        // Act
        var result = await handler.PreHandle(query, null, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Ticket.VideoMismatch");
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldFallbackToIam_WhenTicketOmitted()
    {
        // Arrange
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(authContext);

        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Result.Success);

        var query = new CreatePlaybackSessionQuery(_videoId, Ticket: null, CourseId: _courseId);

        // Act
        var result = await handler.PreHandle(query, authContext, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == "video:Stream" &&
            c.ResourceType == "video" &&
            c.ResourcePath == ResourceArn.ForVideo(_tenantId, _videoId).ResourcePath));
    }

    [Fact]
    public async Task GetVideoKeyPreRequest_ShouldSucceed_WhenValidTicketProvided()
    {
        // Arrange
        var handler = new GetVideoKeyPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider);
        var validPayload = new PlaybackTicketPayload(_tenantId, _userId, _videoId, DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());

        _ticketSigner.TryVerifyTicket("valid.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = validPayload;
                x[2] = null;
                return true;
            });

        var query = new GetVideoKeyQuery(_videoId, "valid.ticket");
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };

        // Act
        var result = await handler.PreHandle(query, authContext, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        await _policyEvaluator.DidNotReceiveWithAnyArgs().Authorize(Arg.Any<AuthorizationContext>());
    }

    [Fact]
    public async Task GetVideoKeyPreRequest_ShouldFallbackToIam_WhenTicketOmitted()
    {
        // Arrange
        var handler = new GetVideoKeyPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider);
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(authContext);

        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Result.Success);

        var query = new GetVideoKeyQuery(_videoId, Ticket: null);

        // Act
        var result = await handler.PreHandle(query, authContext, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == "video:Stream" &&
            c.ResourceType == "video" &&
            c.ResourcePath == ResourceArn.ForVideo(_tenantId, _videoId).ResourcePath));
    }

    [Fact]
    public async Task CreatePlaybackSessionPreRequest_ShouldEvaluateExplicitContext_NotAmbientProvider()
    {
        // Arrange
        var handler = new CreatePlaybackSessionPreRequestHandler(_ticketSigner, _resourceAuthorization, _tenantProvider, Substitute.For<IDeviceProvider>());
        var explicitContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString()
        };
        var differentAmbientContext = new AuthorizationContext
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            AuthenticationMethod = AuthenticationMethod.Principal.ToString()
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(differentAmbientContext);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var query = new CreatePlaybackSessionQuery(_videoId, Ticket: null, CourseId: _courseId);

        // Act
        var result = await handler.PreHandle(query, explicitContext, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        _authContextProvider.DidNotReceiveWithAnyArgs().Get(Arg.Any<CancellationToken>());
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.Id == _userId &&
            c.TenantId == _tenantId &&
            c.RequiredPermission == Permissions.Video.Stream.Name));
    }
}
