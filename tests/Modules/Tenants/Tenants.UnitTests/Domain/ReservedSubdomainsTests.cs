using AlphaZero.Modules.Tenants.Domain;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Tenants.UnitTests.Domain;

public class ReservedSubdomainsTests
{
    private static readonly string[] ExpectedReservedLabels =
    [
        "alphazero", "www", "api", "app", "admin", "auth", "idsrv", "login", "sso", "oauth",
        "cdn", "static", "assets", "media", "files", "docs", "status", "health", "metrics",
        "mail", "smtp", "imap", "pop", "ftp", "ns1", "ns2", "dns",
        "support", "help", "billing", "payments", "checkout", "webhooks",
        "staging", "dev", "test", "demo", "sandbox", "preview",
        "platform", "system", "root", "internal", "public", "global",
        "about", "blog", "legal", "privacy", "terms", "contact", "marketing", "web"
    ];

    [Fact]
    public void All_ShouldContainExact53ReservedLabels()
    {
        ReservedSubdomains.All.Should().HaveCount(53);
        ReservedSubdomains.All.Should().BeEquivalentTo(ExpectedReservedLabels);
    }

    [Theory]
    [InlineData("alphazero")]
    [InlineData("API")]
    [InlineData("  Admin  ")]
    [InlineData("WwW")]
    [InlineData("idsrv")]
    public void IsReserved_WhenExactMatchAfterNormalization_ShouldReturnTrue(string subdomain)
    {
        ReservedSubdomains.IsReserved(subdomain).Should().BeTrue();
    }

    [Theory]
    [InlineData("api-school")]
    [InlineData("my-admin")]
    [InlineData("library")]
    [InlineData("academy")]
    [InlineData("portal")]
    [InlineData("lms")]
    [InlineData("courses")]
    [InlineData("exams")]
    [InlineData("math")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void IsReserved_WhenNotExactReservedLabel_ShouldReturnFalse(string? subdomain)
    {
        ReservedSubdomains.IsReserved(subdomain).Should().BeFalse();
    }
}
