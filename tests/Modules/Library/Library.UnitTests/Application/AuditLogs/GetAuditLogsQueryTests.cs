using AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;
using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Shared.Queries;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace Library.UnitTests.Application.AuditLogs;

public class GetAuditLogsQueryTests
{
    private readonly ILibraryQueryService _queryService = Substitute.For<ILibraryQueryService>();
    private readonly GetAuditLogsQueryValidator _validator = new();

    [Fact]
    public async Task Validator_Should_AllowOmittedLibraryId()
    {
        var result = await _validator.ValidateAsync(new GetAuditLogsQuery(null, null, null, null, 1, 50));
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validator_Should_RejectEmptyGuidLibraryId()
    {
        var result = await _validator.ValidateAsync(new GetAuditLogsQuery(Guid.Empty, null, null, null));
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("Generated", true)]
    [InlineData("Distributed", true)]
    [InlineData("Sold", true)]
    [InlineData("Redeemed", true)]
    [InlineData("Voided", true)]
    [InlineData("Expired", true)]
    [InlineData("InvalidAction", false)]
    public async Task Validator_Should_ValidateAction(string action, bool isValid)
    {
        var result = await _validator.ValidateAsync(new GetAuditLogsQuery(null, action, null, null));
        result.IsValid.Should().Be(isValid);
    }

    [Theory]
    [InlineData(0, 50, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, 101, false)]
    [InlineData(1, 100, true)]
    public async Task Validator_Should_ValidatePagination(int page, int perPage, bool isValid)
    {
        var result = await _validator.ValidateAsync(new GetAuditLogsQuery(null, null, null, null, page, perPage));
        result.IsValid.Should().Be(isValid);
    }

    [Fact]
    public async Task Handler_Should_MapGeneratedActionToMinted()
    {
        _queryService.GetAuditLogsAsync(
            null,
            "Minted",
            null,
            null,
            1,
            50,
            Arg.Any<CancellationToken>())
            .Returns(new PagedResult<LibraryAuditLogDto>([], 0, 1, 50));

        var handler = new GetAuditLogsQueryHandler(_queryService);
        var result = await handler.Handle(new GetAuditLogsQuery(null, "Generated", null, null, 1, 50), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _queryService.Received(1).GetAuditLogsAsync(
            null,
            "Minted",
            null,
            null,
            1,
            50,
            Arg.Any<CancellationToken>());
    }
}
