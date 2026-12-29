using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Queries;
using FluentAssertions;
using NSubstitute;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public sealed class GetEnrollmentAuditQueryHandlerTests
{
    [Fact]
    public async Task Handle_ReturnsNotFound_WhenEnrollmentDoesNotExist()
    {
        var service = Substitute.For<IEnrollmentQueryService>();
        service.GetEnrollmentByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((EnrollmentDto?)null);

        var handler = new GetEnrollmentAuditQueryHandler(service);
        var result = await handler.Handle(new GetEnrollmentAuditQuery(Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Enrollment.NotFound");
        await service.DidNotReceiveWithAnyArgs().ListEnrollmentAuditEntriesAsync(default, default, default);
    }

    [Fact]
    public async Task Handle_ReturnsPagedAuditEntries_WhenEnrollmentExists()
    {
        var enrollmentId = Guid.NewGuid();
        var service = Substitute.For<IEnrollmentQueryService>();
        service.GetEnrollmentByIdAsync(enrollmentId, Arg.Any<CancellationToken>())
            .Returns(new EnrollmentDto(enrollmentId, Guid.NewGuid(), Guid.NewGuid(), "Active", 0, 1, 0, DateTime.UtcNow, Guid.NewGuid()));

        var expected = new PagedResult<EnrollmentAuditEntryDto>(
            [new EnrollmentAuditEntryDto(Guid.NewGuid(), "Suspended", Guid.NewGuid(), DateTime.UtcNow, new() { ["From"] = "Active", ["To"] = "Suspended" })],
            1, 1, 25);
        service.ListEnrollmentAuditEntriesAsync(enrollmentId, 1, 25, Arg.Any<CancellationToken>())
            .Returns(expected);

        var handler = new GetEnrollmentAuditQueryHandler(service);
        var result = await handler.Handle(new GetEnrollmentAuditQuery(enrollmentId, 1, 25), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Page.Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public void Validator_RejectsInvalidPaging(int page, int perPage)
    {
        var validator = new GetEnrollmentAuditQueryValidator();
        validator.Validate(new GetEnrollmentAuditQuery(Guid.NewGuid(), page, perPage)).IsValid.Should().BeFalse();
    }
}
