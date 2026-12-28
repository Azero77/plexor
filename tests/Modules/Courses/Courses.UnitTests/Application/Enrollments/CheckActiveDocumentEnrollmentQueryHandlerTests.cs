using AlphaZero.Modules.Courses.Application.Enrollments.Queries.CheckActiveDocumentEnrollment;
using AlphaZero.Modules.Courses.Application.Queries;
using FluentAssertions;
using NSubstitute;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public sealed class CheckActiveDocumentEnrollmentQueryHandlerTests
{
    [Fact]
    public async Task Handle_DelegatesToQueryService_WithExplicitTenantUserAndDocument()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var service = Substitute.For<IEnrollmentQueryService>();
        service.HasActiveEnrollmentForDocumentAsync(tenantId, userId, documentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var handler = new CheckActiveDocumentEnrollmentQueryHandler(service);
        var result = await handler.Handle(new CheckActiveDocumentEnrollmentQuery(tenantId, userId, documentId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().BeTrue();
        await service.Received(1).HasActiveEnrollmentForDocumentAsync(
            tenantId, userId, documentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Validator_RejectsEmptyIdentifiers()
    {
        var validator = new CheckActiveDocumentEnrollmentQueryValidator();

        validator.Validate(new CheckActiveDocumentEnrollmentQuery(Guid.Empty, Guid.NewGuid(), Guid.NewGuid())).IsValid.Should().BeFalse();
        validator.Validate(new CheckActiveDocumentEnrollmentQuery(Guid.NewGuid(), Guid.Empty, Guid.NewGuid())).IsValid.Should().BeFalse();
        validator.Validate(new CheckActiveDocumentEnrollmentQuery(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty)).IsValid.Should().BeFalse();
        validator.Validate(new CheckActiveDocumentEnrollmentQuery(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())).IsValid.Should().BeTrue();
    }
}
