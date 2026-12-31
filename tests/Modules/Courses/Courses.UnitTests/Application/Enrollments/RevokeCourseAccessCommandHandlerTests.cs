using AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public class RevokeCourseAccessCommandHandlerTests
{
    private readonly IPublishEndpoint _bus = Substitute.For<IPublishEndpoint>();
    private readonly RevokeCourseAccessCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid SourceId = Guid.NewGuid();
    private static readonly Guid AuditReference = Guid.NewGuid();

    public RevokeCourseAccessCommandHandlerTests()
    {
        _handler = new RevokeCourseAccessCommandHandler(_bus,
            Substitute.For<ILogger<RevokeCourseAccessCommandHandler>>());
    }

    private static RevokeCourseAccessCommand Command(string sourceType, string causeType) =>
        new(SourceId, sourceType, UserId, TenantId, $"az:course:{TenantId}:courses/course/{Guid.NewGuid()}",
            new AccessRevocationCause(causeType, Guid.NewGuid(), AuditReference));

    [Fact]
    public async Task Handle_Should_PublishSourceAwareRevoke_Verbatim()
    {
        var command = Command("Purchase", "Dispute");

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _bus.Received(1).Publish(
            Arg.Is<RevokeCourseAccessCommand>(c =>
                c.SourceId == SourceId &&
                c.SourceType == "Purchase" &&
                c.UserId == UserId &&
                c.TenantId == TenantId &&
                c.Cause.CauseType == "Dispute" &&
                c.Cause.CauseId == command.Cause.CauseId &&
                c.Cause.AuditReference == AuditReference),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_BeSuccessfulNoOp_OnRedelivery()
    {
        var command = Command("AccessCode", "LibraryAccessCodeRevocation");

        var first = await _handler.Handle(command, CancellationToken.None);
        var second = await _handler.Handle(command, CancellationToken.None);

        first.IsError.Should().BeFalse();
        second.IsError.Should().BeFalse();
    }
}
