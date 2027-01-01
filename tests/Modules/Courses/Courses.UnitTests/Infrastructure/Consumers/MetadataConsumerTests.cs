using AlphaZero.Modules.Assessments.IntegrationEvents;
using AlphaZero.Modules.Courses.Application;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Modules.Courses.Application.Courses.Commands.SyncResourceMetadata;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Consumers;
using AlphaZero.Modules.Courses.Infrastructure.Consumers.Videos;
using AlphaZero.Modules.Documents.IntegrationEvents;
using AlphaZero.Modules.VideoUploading.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Consumers;

public class MetadataConsumerTests
{
    private readonly Mock<ICoursesModule> _coursesModuleMock;
    private readonly Mock<ILogger<VideoUploadedEventHandler>> _videoUploadedLoggerMock;
    private readonly Mock<ILogger<MarkCourseAssetFailedCommandHandler>> _failedHandlerLoggerMock;

    public MetadataConsumerTests()
    {
        _coursesModuleMock = new Mock<ICoursesModule>();
        _videoUploadedLoggerMock = new Mock<ILogger<VideoUploadedEventHandler>>();
        _failedHandlerLoggerMock = new Mock<ILogger<MarkCourseAssetFailedCommandHandler>>();
    }

    [Fact]
    public async Task VideoUploadedEventHandler_Should_SendCommand()
    {
        // Arrange
        var consumer = new VideoUploadedEventHandler(_coursesModuleMock.Object, _videoUploadedLoggerMock.Object);
        var contextMock = new Mock<ConsumeContext<VideoPublishedIntegrationEvent>>();
        var tenantId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var expectedArn = ResourceArn.ForVideo(tenantId, videoId);
        var msg = new VideoPublishedIntegrationEvent(videoId, tenantId, "master.m3u8");
        contextMock.Setup(x => x.Message).Returns(msg);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<MarkCourseAssetAvailableCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success);

        // Act
        await consumer.Consume(contextMock.Object);

        // Assert
        _coursesModuleMock.Verify(x => x.Send(
            It.Is<MarkCourseAssetAvailableCommand>(cmd => cmd.TenantId == tenantId && cmd.ResourceArn.Equals(expectedArn)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VideoUploadingFailedEventHandler_Should_SendCommand()
    {
        // Arrange
        var consumer = new VideoUploadingFailedEventHandler(_coursesModuleMock.Object, new Mock<ILogger<VideoUploadingFailedEventHandler>>().Object);
        var contextMock = new Mock<ConsumeContext<VideoProcessingFailedEvent>>();
        var tenantId = Guid.NewGuid();
        var videoId = Guid.NewGuid();
        var expectedArn = ResourceArn.ForVideo(tenantId, videoId);
        var msg = new VideoProcessingFailedEvent(videoId, tenantId, "failed");
        contextMock.Setup(x => x.Message).Returns(msg);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<MarkCourseAssetFailedCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success);

        // Act
        await consumer.Consume(contextMock.Object);

        // Assert
        _coursesModuleMock.Verify(x => x.Send(
            It.Is<MarkCourseAssetFailedCommand>(cmd => cmd.TenantId == tenantId && cmd.ResourceArn.Equals(expectedArn)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MarkCourseAssetFailedCommandHandler_Should_ReturnSuccess_WhenAssetNotFound()
    {
        // Arrange (D6 verification)
        var tenantId = Guid.NewGuid();
        var repoMock = new Mock<IRepository<CourseAsset>>();
        repoMock.Setup(r => r.Get(It.IsAny<System.Linq.Expressions.Expression<Func<CourseAsset, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CourseAsset>());

        var handler = new MarkCourseAssetFailedCommandHandler(repoMock.Object, _failedHandlerLoggerMock.Object);
        var command = new MarkCourseAssetFailedCommand(tenantId, ResourceArn.ForVideo(tenantId, Guid.NewGuid()), "Transcoding failed");

        // Act
        var result = await handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        repoMock.Verify(r => r.Update(It.IsAny<CourseAsset>()), Times.Never);
    }

    [Fact]
    public async Task VideoMetadataChangedConsumer_Should_DispatchSyncResourceMetadataCommand()
    {
        // Arrange
        var consumer = new VideoMetadataChangedConsumer(_coursesModuleMock.Object);
        var contextMock = new Mock<ConsumeContext<VideoMetadataChangedIntegrationEvent>>();
        var videoId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var expectedArn = ResourceArn.ForVideo(tenantId, videoId);
        var msg = new VideoMetadataChangedIntegrationEvent(videoId, tenantId, "Updated Video", "New Description");
        contextMock.Setup(x => x.Message).Returns(msg);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<SyncResourceMetadataCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success);

        // Act
        await consumer.Consume(contextMock.Object);

        // Assert
        _coursesModuleMock.Verify(x => x.Send(
            It.Is<SyncResourceMetadataCommand>(cmd =>
                cmd.TenantId == tenantId &&
                cmd.ResourceArn.Equals(expectedArn) &&
                cmd.Metadata.GetProperty("Title").GetString() == "Updated Video" &&
                cmd.Metadata.GetProperty("Description").GetString() == "New Description"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DocumentMetadataChangedConsumer_Should_DispatchSyncResourceMetadataCommand()
    {
        // Arrange
        var consumer = new DocumentMetadataChangedConsumer(_coursesModuleMock.Object);
        var contextMock = new Mock<ConsumeContext<DocumentMetadataChangedIntegrationEvent>>();
        var documentId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var expectedArn = ResourceArn.ForDocument(tenantId, documentId);
        var msg = new DocumentMetadataChangedIntegrationEvent(documentId, tenantId, "Updated Document", "Doc Description", "pdf", 2048);
        contextMock.Setup(x => x.Message).Returns(msg);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<SyncResourceMetadataCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success);

        // Act
        await consumer.Consume(contextMock.Object);

        // Assert
        _coursesModuleMock.Verify(x => x.Send(
            It.Is<SyncResourceMetadataCommand>(cmd =>
                cmd.TenantId == tenantId &&
                cmd.ResourceArn.Equals(expectedArn) &&
                cmd.Metadata.GetProperty("Title").GetString() == "Updated Document" &&
                cmd.Metadata.GetProperty("Description").GetString() == "Doc Description" &&
                cmd.Metadata.GetProperty("FileSize").GetInt64() == 2048 &&
                cmd.Metadata.GetProperty("ContentType").GetString() == "pdf"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AssessmentMetadataChangedConsumer_Should_DispatchSyncResourceMetadataCommand()
    {
        // Arrange
        var consumer = new AssessmentMetadataChangedConsumer(_coursesModuleMock.Object);
        var contextMock = new Mock<ConsumeContext<AssessmentMetadataChangedIntegrationEvent>>();
        var assessmentId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var expectedArn = ResourceArn.ForAssessment(tenantId, assessmentId);
        var msg = new AssessmentMetadataChangedIntegrationEvent(assessmentId, tenantId, "Updated Assessment", "Practice", 80, "Published");
        contextMock.Setup(x => x.Message).Returns(msg);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<SyncResourceMetadataCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success);

        // Act
        await consumer.Consume(contextMock.Object);

        // Assert
        _coursesModuleMock.Verify(x => x.Send(
            It.Is<SyncResourceMetadataCommand>(cmd =>
                cmd.TenantId == tenantId &&
                cmd.ResourceArn.Equals(expectedArn) &&
                cmd.Metadata.GetProperty("Title").GetString() == "Updated Assessment" &&
                cmd.Metadata.GetProperty("Type").GetString() == "Practice" &&
                cmd.Metadata.GetProperty("PassingScore").GetDecimal() == 80 &&
                cmd.Metadata.GetProperty("Status").GetString() == "Published"),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
