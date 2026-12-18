using System.Text.Json;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using FluentAssertions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashWireSerializationTests
{
    [Fact]
    public void Deserializes_numeric_and_string_transaction_ids_without_double_precision_loss()
    {
        const string json = """
            [
              { "transaction_id": 184627893, "amount": 0.1, "currency": "USD", "direction": "incoming", "occurred_at": "2026-11-07T15:03:00+03:00" },
              { "transaction_id": "8312431", "amount": "50000.00", "currency": "SYP", "direction": "incoming", "occurred_at": "2026-11-07T15:03:00+03:00" },
              { "transaction_id": 90071992547409931234, "amount": 99999999999999.99, "currency": "SYP", "direction": "outgoing", "occurred_at": "2026-11-07T15:03:00+03:00" }
            ]
            """;

        var items = JsonSerializer.Deserialize<List<ShamCashWebhookTransactionDto>>(json, ShamCashJson.Options);

        items.Should().NotBeNull();
        items!.Should().HaveCount(3);
        items[0].TransactionId.Should().Be("184627893");
        items[0].Amount.Should().Be(0.1m);
        items[1].TransactionId.Should().Be("8312431");
        items[1].Amount.Should().Be(50000.00m);
        items[2].TransactionId.Should().Be("90071992547409931234");
        items[2].Amount.Should().Be(99999999999999.99m);
    }

    [Theory]
    [InlineData("""{ "transaction_id": "abc" }""")]
    [InlineData("""{ "transaction_id": -5 }""")]
    [InlineData("""{ "transaction_id": "" }""")]
    [InlineData("""{ "transaction_id": 12.34 }""")]
    public void Rejects_non_digit_transaction_ids(string json)
    {
        var act = () => JsonSerializer.Deserialize<ShamCashWebhookTransactionDto>(json, ShamCashJson.Options);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Reads_available_with_fallback_to_balance_on_get_balances_response()
    {
        const string withBalanceOnly = """
            {
              "status": "success",
              "code": "SUCCESS",
              "message": "ok",
              "data": {
                "account_id": "acc_1",
                "balances": [
                  { "currency": { "id": 1, "code": "USD" }, "balance": 125.5, "blocked": 5.0 },
                  { "currency": { "id": 2, "code": "SYP" }, "available": "50000", "balance": "99999", "blocked": "0" }
                ]
              }
            }
            """;

        var envelope = JsonSerializer.Deserialize<ShamCashEnvelope<ShamCashBalancesDataDto>>(withBalanceOnly, ShamCashJson.Options);

        envelope!.Data!.Balances.Should().HaveCount(2);
        envelope.Data.Balances[0].Currency.Code.Should().Be("USD");
        envelope.Data.Balances[0].EffectiveAvailable.Should().Be(125.5m);
        envelope.Data.Balances[0].Blocked.Should().Be(5.0m);
        envelope.Data.Balances[1].Currency.Code.Should().Be("SYP");
        envelope.Data.Balances[1].EffectiveAvailable.Should().Be(50000m);
    }

    [Fact]
    public void Formats_transaction_window_timestamps_with_explicit_iso8601_offset()
    {
        var utcTime = new DateTime(2026, 11, 7, 12, 3, 4, DateTimeKind.Utc);

        var formatted = ShamCashJson.FormatIso8601WithExplicitOffset(utcTime);

        formatted.Should().Be("2026-11-07T12:03:04+00:00");
        DateTimeOffset.Parse(formatted).UtcDateTime.Should().Be(utcTime);
    }

    [Fact]
    public void Formats_decimal_amounts_cleanly_without_trailing_fractional_zeros()
    {
        ShamCashJson.FormatAmount(50000.00m).Should().Be("50000");
        ShamCashJson.FormatAmount(12.50m).Should().Be("12.5");
        ShamCashJson.FormatAmount(0.10m).Should().Be("0.1");
        ShamCashJson.FormatAmount(19.99m).Should().Be("19.99");
    }
}
