using System.Security.Claims;
using AlphaZero.Modules.VideoUploading.Application.Commands.Delete;
using AlphaZero.Modules.VideoUploading.Application.Repositories;
using AlphaZero.Modules.VideoUploading.Application.Streaming.Queries;
using AlphaZero.Modules.VideoUploading.Domain.Models;
using AlphaZero.Modules.VideoUploading.Infrastructure.Streaming;
using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using AlphaZero.Modules.VideoUploading.Presentation.Hubs;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using Aspire.Shared;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace VideoUploading.Tests.Integration;

public class VideoSecurityUnitTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _videoId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();

    private Video CreateVideo(Guid tenantId, Guid videoId, string encryptionMethod = "None")
    {
        var metadata = new AlphaZero.Modules.VideoUploading.Domain.Models.VideoMetadata(
            originalFileName: "lesson.mp4",
            contentType: "video/mp4",
            fileSize: 1024,
            transcodingMethod: "FFMPEG",
            encryptionMethod: encryptionMethod);

        return Video.Create(
            videoId,
            tenantId,
            "Test Video",
            "Test Description",
            metadata,
            DateTime.UtcNow).Value;
    }

    // ---------------------------------------------------------
    // DatabaseCloudFlareCdnVideoStreamingService
    // ---------------------------------------------------------

    [Fact]
    public async Task GetStreamingInfo_WhenEncryptionIsNone_ReturnsNoneAndNullLicenseUrl()
    {
        var video = CreateVideo(_tenantId, _videoId, "None");
        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(_videoId, Arg.Any<CancellationToken>()).Returns(video);

        var service = new DatabaseCloudFlareCdnVideoStreamingService(
            new AWSResources { VideoCdnDomain = "cdn.example.com" },
            repo);

        var result = await service.GetStreamingInfo(_videoId);

        result.IsError.Should().BeFalse();
        result.Value.encryptionMethod.Should().Be("None");
        result.Value.licenseUrl.Should().BeNull();
    }

    [Fact]
    public async Task GetStreamingInfo_WhenEncryptionIsClearKey_ReturnsClearKeyAndLicenseUrl()
    {
        var video = CreateVideo(_tenantId, _videoId, "ClearKey");
        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(_videoId, Arg.Any<CancellationToken>()).Returns(video);

        var service = new DatabaseCloudFlareCdnVideoStreamingService(
            new AWSResources { VideoCdnDomain = "cdn.example.com" },
            repo);

        var result = await service.GetStreamingInfo(_videoId);

        result.IsError.Should().BeFalse();
        result.Value.encryptionMethod.Should().Be("ClearKey");
        result.Value.licenseUrl.Should().Be($"/api/video/keys/{_videoId}");
    }

    [Fact]
    public async Task GetStreamingInfo_WhenEncryptionIsNullOrEmpty_DefaultsToNoneAndNullLicenseUrl()
    {
        var video = CreateVideo(_tenantId, _videoId, "");
        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(_videoId, Arg.Any<CancellationToken>()).Returns(video);

        var service = new DatabaseCloudFlareCdnVideoStreamingService(
            new AWSResources { VideoCdnDomain = "cdn.example.com" },
            repo);

        var result = await service.GetStreamingInfo(_videoId);

        result.IsError.Should().BeFalse();
        result.Value.encryptionMethod.Should().Be("None");
        result.Value.licenseUrl.Should().BeNull();
    }

    // ---------------------------------------------------------
    // GetStreamingInfoPreRequestHandler
    // ---------------------------------------------------------

    [Fact]
    public async Task GetStreamingInfoPreRequest_AllowsValidTicketWithoutIamEvaluation()
    {
        var ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        var payload = new PlaybackTicketPayload(
            _tenantId, _userId, _courseId, _itemId, _videoId,
            DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());

        ticketSigner.TryVerifyTicket("valid.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = payload;
                x[2] = null;
                return true;
            });

        var handler = new GetStreamingInfoPreRequestHandler(ticketSigner, evaluator, tenantProvider);

        var result = await handler.PreHandle(new GetStreaminInfoForVideoQuery(_videoId, "valid.ticket"), null, CancellationToken.None);

        result.IsError.Should().BeFalse();
        await evaluator.DidNotReceiveWithAnyArgs().Authorize(Arg.Any<AuthorizationContext>());
    }

    [Fact]
    public async Task GetStreamingInfoPreRequest_RejectsInvalidTicketWithForbidden()
    {
        var ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        var tenantProvider = Substitute.For<ITenantProvider>();

        ticketSigner.TryVerifyTicket("bad.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = null;
                x[2] = "Invalid signature";
                return false;
            });

        var handler = new GetStreamingInfoPreRequestHandler(ticketSigner, evaluator, tenantProvider);

        var result = await handler.PreHandle(new GetStreaminInfoForVideoQuery(_videoId, "bad.ticket"), null, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.InvalidOrExpired");
    }

    [Fact]
    public async Task GetStreamingInfoPreRequest_RejectsMismatchedVideoTicketWithForbidden()
    {
        var ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        var payload = new PlaybackTicketPayload(
            _tenantId, _userId, _courseId, _itemId, Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());

        ticketSigner.TryVerifyTicket("other.ticket", out Arg.Any<PlaybackTicketPayload?>(), out Arg.Any<string?>())
            .Returns(x =>
            {
                x[1] = payload;
                x[2] = null;
                return true;
            });

        var handler = new GetStreamingInfoPreRequestHandler(ticketSigner, evaluator, tenantProvider);

        var result = await handler.PreHandle(new GetStreaminInfoForVideoQuery(_videoId, "other.ticket"), null, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        result.FirstError.Code.Should().Be("Ticket.VideoMismatch");
    }

    [Fact]
    public async Task GetStreamingInfoPreRequest_RejectsAnonymousWithoutTicketWithUnauthorized()
    {
        var ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        var tenantProvider = Substitute.For<ITenantProvider>();

        var handler = new GetStreamingInfoPreRequestHandler(ticketSigner, evaluator, tenantProvider);

        var result = await handler.PreHandle(new GetStreaminInfoForVideoQuery(_videoId, null), null, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task GetStreamingInfoPreRequest_ChecksVideoStreamPermissionWhenNoTicket()
    {
        var ticketSigner = Substitute.For<IPlaybackTicketSigner>();
        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);
        evaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.Principal.ToString()
        };

        var handler = new GetStreamingInfoPreRequestHandler(ticketSigner, evaluator, tenantProvider);

        var result = await handler.PreHandle(new GetStreaminInfoForVideoQuery(_videoId, null), authContext, CancellationToken.None);

        result.IsError.Should().BeFalse();
        await evaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == "video:Stream" &&
            c.ResourcePath == ResourceArn.ForVideo(_tenantId, _videoId).ResourcePath));
    }

    // ---------------------------------------------------------
    // DeleteVideoCommandHandler
    // ---------------------------------------------------------

    [Fact]
    public async Task DeleteVideo_SameTenant_RemovesAndPublishesDeletionEvent()
    {
        var video = CreateVideo(_tenantId, _videoId);
        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(_videoId, Arg.Any<CancellationToken>()).Returns(video);
        var uow = Substitute.For<IUnitOfWork>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger<DeleteVideoCommandHandler>>();

        var handler = new DeleteVideoCommandHandler(repo, uow, tenantProvider, publishEndpoint, logger);

        var result = await handler.Handle(new DeleteVideoCommand(_videoId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        repo.Received(1).Remove(video);
        await publishEndpoint.Received(1).Publish(
            Arg.Is<VideoDeletedIntegrationEvent>(e =>
                e.VideoId == _videoId &&
                e.TenantId == _tenantId &&
                e.SourceKey == video.SourceKey),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteVideo_CrossTenant_ReturnsNotFoundAndDoesNotDeleteOrPublish()
    {
        var video = CreateVideo(_otherTenantId, _videoId);
        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(_videoId, Arg.Any<CancellationToken>()).Returns(video);
        var uow = Substitute.For<IUnitOfWork>();
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);
        var publishEndpoint = Substitute.For<IPublishEndpoint>();
        var logger = Substitute.For<ILogger<DeleteVideoCommandHandler>>();

        var handler = new DeleteVideoCommandHandler(repo, uow, tenantProvider, publishEndpoint, logger);

        var result = await handler.Handle(new DeleteVideoCommand(_videoId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        repo.DidNotReceive().Remove(Arg.Any<Video>());
        await publishEndpoint.DidNotReceiveWithAnyArgs().Publish<VideoDeletedIntegrationEvent>(Arg.Any<VideoDeletedIntegrationEvent>(), Arg.Any<CancellationToken>());
    }

    // ---------------------------------------------------------
    // VideoProgressHub.JoinVideoGroup
    // ---------------------------------------------------------

    private (VideoProgressHub Hub, IGroupManager Groups, IPolicyEvaluatorService Evaluator, IVideoRepository Repo) CreateHub(
        Guid? tenantId,
        AuthorizationContext? authContext,
        Video? video)
    {
        var authProvider = Substitute.For<IAuthorizationContextProvider>();
        authProvider.Get(Arg.Any<CancellationToken>()).Returns(authContext);

        var evaluator = Substitute.For<IPolicyEvaluatorService>();
        evaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Result.Success);

        var repo = Substitute.For<IVideoRepository>();
        repo.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(video);

        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(tenantId);

        var groups = Substitute.For<IGroupManager>();
        var hubContext = Substitute.For<HubCallerContext>();
        hubContext.ConnectionId.Returns("conn-1");
        hubContext.ConnectionAborted.Returns(CancellationToken.None);

        var hub = new VideoProgressHub(authProvider, evaluator, repo, tenantProvider)
        {
            Groups = groups,
            Context = hubContext
        };

        return (hub, groups, evaluator, repo);
    }

    [Fact]
    public async Task JoinVideoGroup_InvalidGuid_ThrowsHubException()
    {
        var (hub, groups, _, _) = CreateHub(_tenantId, null, null);

        var act = () => hub.JoinVideoGroup("not-a-guid");

        await act.Should().ThrowAsync<HubException>();
        await groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinVideoGroup_Unauthenticated_ThrowsHubException()
    {
        var video = CreateVideo(_tenantId, _videoId);
        var (hub, groups, _, _) = CreateHub(_tenantId, null, video);

        var act = () => hub.JoinVideoGroup(_videoId.ToString());

        await act.Should().ThrowAsync<HubException>();
        await groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinVideoGroup_CrossTenantVideo_ThrowsHubException()
    {
        var video = CreateVideo(_otherTenantId, _videoId);
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.Principal.ToString()
        };
        var (hub, groups, _, _) = CreateHub(_tenantId, authContext, video);

        var act = () => hub.JoinVideoGroup(_videoId.ToString());

        await act.Should().ThrowAsync<HubException>();
        await groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinVideoGroup_MissingVideoViewPermission_ThrowsHubException()
    {
        var video = CreateVideo(_tenantId, _videoId);
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.Principal.ToString()
        };
        var (hub, groups, evaluator, _) = CreateHub(_tenantId, authContext, video);
        evaluator.Authorize(Arg.Any<AuthorizationContext>())
            .Returns(Error.Forbidden("Access.Denied", "Denied"));

        var act = () => hub.JoinVideoGroup(_videoId.ToString());

        await act.Should().ThrowAsync<HubException>();
        await groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task JoinVideoGroup_SameTenantWithVideoView_AddsToGroup()
    {
        var video = CreateVideo(_tenantId, _videoId);
        var authContext = new AuthorizationContext
        {
            Id = _userId,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.Principal.ToString()
        };
        var (hub, groups, evaluator, _) = CreateHub(_tenantId, authContext, video);

        await hub.JoinVideoGroup(_videoId.ToString());

        await evaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == "video:View" &&
            c.ResourcePath == ResourceArn.ForVideo(_tenantId, _videoId).ResourcePath));
        await groups.Received(1).AddToGroupAsync("conn-1", $"video-{_videoId}", Arg.Any<CancellationToken>());
    }
}
