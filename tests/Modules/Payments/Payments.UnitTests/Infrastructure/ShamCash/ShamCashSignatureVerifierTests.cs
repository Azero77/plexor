using System.Security.Cryptography;
using System.Text;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashSignatureVerifierTests
{
    private const string Secret = "whsec_shamcash_test_secret";

    [Fact]
    public void Accepts_valid_signature_within_tolerance_over_exact_raw_bytes()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var rawBody = Encoding.UTF8.GetBytes("[{\"account_id\":\"acc_1\",\"invoices\":[]}]");
        var timestamp = new DateTimeOffset(now.AddSeconds(-299)).ToUnixTimeSeconds();
        var sigHeader = Sign(timestamp, rawBody, Secret);

        var result = ShamCashSignatureVerifier.Verify(sigHeader, rawBody, Secret, now);

        result.IsError.Should().BeFalse();
    }

    [Fact]
    public void Rejects_when_raw_bytes_differ_even_with_semantically_identical_json()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var originalBytes = Encoding.UTF8.GetBytes("[{\"account_id\":\"acc_1\",\"invoices\":[]}]");
        var reserializedBytes = Encoding.UTF8.GetBytes("[ { \"account_id\": \"acc_1\", \"invoices\": [] } ]");
        var timestamp = new DateTimeOffset(now).ToUnixTimeSeconds();
        var sigHeader = Sign(timestamp, originalBytes, Secret);

        var result = ShamCashSignatureVerifier.Verify(sigHeader, reserializedBytes, Secret, now);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("t=1700000000,v1=NOTHEX")]
    [InlineData("t=1700000000,v1=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // uppercase rejected per spec
    [InlineData("t=1700000000,v1=abcd")] // wrong length
    public void Rejects_missing_or_malformed_signature_header_as_unauthorized(string? header)
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var rawBody = Encoding.UTF8.GetBytes("[]");

        var result = ShamCashSignatureVerifier.Verify(header, rawBody, Secret, now);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(301)]
    public void Rejects_stale_or_too_far_future_timestamp_beyond_300_seconds_as_unauthorized(int offsetSeconds)
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var rawBody = Encoding.UTF8.GetBytes("[]");
        var timestamp = new DateTimeOffset(now.AddSeconds(offsetSeconds)).ToUnixTimeSeconds();
        var sigHeader = Sign(timestamp, rawBody, Secret);

        var result = ShamCashSignatureVerifier.Verify(sigHeader, rawBody, Secret, now);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public void Rejects_wrong_secret_as_unauthorized()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var rawBody = Encoding.UTF8.GetBytes("[]");
        var timestamp = new DateTimeOffset(now).ToUnixTimeSeconds();
        var sigHeader = Sign(timestamp, rawBody, "wrong-secret");

        var result = ShamCashSignatureVerifier.Verify(sigHeader, rawBody, Secret, now);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    private static string Sign(long timestamp, byte[] rawBody, string secret)
    {
        var prefix = Encoding.UTF8.GetBytes($"{timestamp}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"t={timestamp},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }
}
