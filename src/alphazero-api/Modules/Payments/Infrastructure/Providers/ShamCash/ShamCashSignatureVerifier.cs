using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public static partial class ShamCashSignatureVerifier
{
    public const int ToleranceSeconds = 300;
    public const string SignatureHeaderName = "X-ShamCash-Signature";
    public const string EventIdHeaderName = "X-ShamCash-Event-ID";

    [GeneratedRegex(@"^t=(\d+),v1=([0-9a-f]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex SignatureRegex();

    public readonly record struct ParsedSignature(long TimestampSeconds, string TimestampText, byte[] ExpectedDigest);

    public static ErrorOr<ParsedSignature> ParseAndValidateTimestamp(string? signatureHeader, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader))
            return Error.Unauthorized("Webhook.MissingSignature", "Missing X-ShamCash-Signature header.");

        var match = SignatureRegex().Match(signatureHeader.Trim());
        if (!match.Success)
            return Error.Unauthorized("Webhook.MalformedSignature", "Malformed X-ShamCash-Signature header.");

        var timestampText = match.Groups[1].Value;
        if (!long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
            return Error.Unauthorized("Webhook.MalformedSignature", "Invalid X-ShamCash-Signature timestamp.");

        var normalizedNow = utcNow.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)
            : utcNow.ToUniversalTime();
        var nowUnix = new DateTimeOffset(normalizedNow, TimeSpan.Zero).ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - timestamp) > ToleranceSeconds)
            return Error.Unauthorized("Webhook.StaleSignature", "X-ShamCash-Signature timestamp is outside the 300-second replay window.");

        var digestBytes = Convert.FromHexString(match.Groups[2].Value);
        return new ParsedSignature(timestamp, timestampText, digestBytes);
    }

    public static ErrorOr<Success> Verify(
        string? signatureHeader,
        ReadOnlySpan<byte> rawBody,
        string? signingSecret,
        DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(signingSecret))
            return Error.Unauthorized("Webhook.InvalidSignature", "Webhook signing secret is unavailable.");

        var parsed = ParseAndValidateTimestamp(signatureHeader, utcNow);
        if (parsed.IsError)
            return parsed.Errors;

        return VerifyParsed(parsed.Value, rawBody, signingSecret)
            ? Result.Success
            : Error.Unauthorized("Webhook.InvalidSignature", "Webhook signature verification failed.");
    }

    public static bool VerifyParsed(
        in ParsedSignature parsed,
        ReadOnlySpan<byte> rawBody,
        string signingSecret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(signingSecret);
        var prefixBytes = Encoding.UTF8.GetBytes($"{parsed.TimestampText}.");

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keyBytes);
        hmac.AppendData(prefixBytes);
        hmac.AppendData(rawBody);
        Span<byte> computed = stackalloc byte[32];
        hmac.GetHashAndReset(computed);

        return CryptographicOperations.FixedTimeEquals(computed, parsed.ExpectedDigest);
    }
}
