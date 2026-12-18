using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public static class ShamCashJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        return options;
    }

    public static string FormatAmount(decimal amount) =>
        amount.ToString("0.############################", CultureInfo.InvariantCulture);

    public static string FormatIso8601WithExplicitOffset(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return new DateTimeOffset(utc, TimeSpan.Zero)
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
    }
}

public sealed class ShamCashTransactionIdJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
            {
                var raw = reader.GetString()?.Trim();
                return ValidateDigits(raw);
            }
            case JsonTokenType.Number:
            {
                var raw = reader.HasValueSequence
                    ? Encoding.UTF8.GetString(reader.ValueSequence.ToArray())
                    : Encoding.UTF8.GetString(reader.ValueSpan);
                return ValidateDigits(raw.Trim());
            }
            default:
                throw new JsonException($"Expected string or integer token for ShamCash transaction_id, got {reader.TokenType}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);

    private static string ValidateDigits(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw new JsonException("ShamCash transaction_id cannot be empty.");

        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
                throw new JsonException($"ShamCash transaction_id '{value}' must be a canonical digit string.");
        }

        return value;
    }
}

public sealed class ShamCashDecimalJsonConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ReadDecimalCore(ref reader);

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ShamCashJson.FormatAmount(value));

    internal static decimal ReadDecimalCore(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetDecimal(out var numericValue))
                    return numericValue;
                throw new JsonException("Numeric ShamCash amount could not be parsed as System.Decimal.");

            case JsonTokenType.String:
            {
                var raw = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(raw))
                    throw new JsonException("String ShamCash amount cannot be empty.");
                if (decimal.TryParse(
                        raw,
                        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture,
                        out var parsed))
                {
                    return parsed;
                }

                throw new JsonException($"Invalid ShamCash decimal string '{raw}'.");
            }

            default:
                throw new JsonException($"Expected number or string for ShamCash amount, got {reader.TokenType}.");
        }
    }
}

public sealed class ShamCashNullableDecimalJsonConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null
            ? null
            : ShamCashDecimalJsonConverter.ReadDecimalCore(ref reader);

    public override void Write(Utf8JsonWriter writer, decimal? value, JsonSerializerOptions options)
    {
        if (value is null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(ShamCashJson.FormatAmount(value.Value));
    }
}
