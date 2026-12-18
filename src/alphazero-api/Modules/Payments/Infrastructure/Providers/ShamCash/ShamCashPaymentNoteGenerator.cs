using System.Security.Cryptography;
using System.Text;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

/// <summary>
/// Derives deterministic, unpredictable single-use ShamCash payment notes from CheckoutSessionId (ADR-0010).
/// </summary>
public static class ShamCashPaymentNoteGenerator
{
    private const string Prefix = "AZ1-";
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int NoteSuffixLength = 10;

    public static string Generate(string noteKey, Guid checkoutSessionId)
    {
        if (string.IsNullOrWhiteSpace(noteKey))
            throw new ArgumentException("ShamCash note HMAC key must not be empty.", nameof(noteKey));
        if (checkoutSessionId == Guid.Empty)
            throw new ArgumentException("CheckoutSessionId must not be empty.", nameof(checkoutSessionId));

        Span<byte> keyBytes = Encoding.UTF8.GetByteCount(noteKey) <= 256
            ? stackalloc byte[Encoding.UTF8.GetByteCount(noteKey)]
            : new byte[Encoding.UTF8.GetByteCount(noteKey)];
        Encoding.UTF8.GetBytes(noteKey, keyBytes);

        Span<byte> messageBytes = stackalloc byte[36];
        checkoutSessionId.TryFormat(messageBytes, out var written, "D");

        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(keyBytes, messageBytes[..written], digest);

        // 10 Base32 characters require 50 bits = 7 bytes (56 bits).
        var encoded = EncodeBase32UpperNoPadding(digest[..7]);
        return string.Concat(Prefix, encoded.AsSpan(0, NoteSuffixLength));
    }

    public static string EncodeBase32UpperNoPadding(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;

        var outputLength = (data.Length * 8 + 4) / 5;
        return string.Create(outputLength, data.ToArray(), static (chars, bytes) =>
        {
            var buffer = 0;
            var bitsLeft = 0;
            var index = 0;

            foreach (var b in bytes)
            {
                buffer = (buffer << 8) | b;
                bitsLeft += 8;
                while (bitsLeft >= 5)
                {
                    bitsLeft -= 5;
                    chars[index++] = Base32Alphabet[(buffer >> bitsLeft) & 0x1F];
                }
            }

            if (bitsLeft > 0)
            {
                chars[index++] = Base32Alphabet[(buffer << (5 - bitsLeft)) & 0x1F];
            }
        });
    }
}
