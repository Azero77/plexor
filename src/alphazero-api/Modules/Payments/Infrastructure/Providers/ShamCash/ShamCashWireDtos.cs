using System.Text.Json.Serialization;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed record ShamCashEnvelope<TData>
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("data")]
    public TData? Data { get; init; }
}

public sealed record ShamCashCurrencyDto
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;
}

public sealed record ShamCashAccountDto
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("address")]
    public string? Address { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("subscription_type")]
    public string? SubscriptionType { get; init; }

    [JsonPropertyName("provider_session_status")]
    public string ProviderSessionStatus { get; init; } = string.Empty;

    [JsonPropertyName("subscription_expires_at")]
    public DateTimeOffset? SubscriptionExpiresAt { get; init; }
}

public sealed record ShamCashBalancesDataDto
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("balances")]
    public List<ShamCashBalanceItemDto> Balances { get; init; } = [];
}

public sealed record ShamCashBalanceItemDto
{
    [JsonPropertyName("currency")]
    public ShamCashCurrencyDto Currency { get; init; } = default!;

    [JsonPropertyName("available")]
    [JsonConverter(typeof(ShamCashNullableDecimalJsonConverter))]
    public decimal? Available { get; init; }

    [JsonPropertyName("balance")]
    [JsonConverter(typeof(ShamCashNullableDecimalJsonConverter))]
    public decimal? Balance { get; init; }

    [JsonPropertyName("blocked")]
    [JsonConverter(typeof(ShamCashNullableDecimalJsonConverter))]
    public decimal? Blocked { get; init; }

    [JsonIgnore]
    public decimal EffectiveAvailable => Available ?? Balance ?? 0m;
}

public sealed record ShamCashTransactionsDataDto
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("transactions")]
    public List<ShamCashTransactionDto> Transactions { get; init; } = [];
}

public sealed record ShamCashTransactionDto
{
    [JsonPropertyName("transaction_id")]
    [JsonConverter(typeof(ShamCashTransactionIdJsonConverter))]
    public string TransactionId { get; init; } = string.Empty;

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(ShamCashDecimalJsonConverter))]
    public decimal Amount { get; init; }

    [JsonPropertyName("currency")]
    public ShamCashCurrencyDto Currency { get; init; } = default!;

    [JsonPropertyName("occurred_at")]
    public DateTimeOffset OccurredAt { get; init; }

    [JsonPropertyName("receiver_name")]
    public string? ReceiverName { get; init; }

    [JsonPropertyName("sender_name")]
    public string? SenderName { get; init; }

    [JsonPropertyName("sender_address")]
    public string? SenderAddress { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

public sealed record ShamCashCreateInvoiceRequest
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("payment_note")]
    public string PaymentNote { get; init; } = string.Empty;

    [JsonPropertyName("amount")]
    public string Amount { get; init; } = string.Empty;

    [JsonPropertyName("currency")]
    public string Currency { get; init; } = string.Empty;

    [JsonPropertyName("expires_in_minutes")]
    public int ExpiresInMinutes { get; init; }

    [JsonPropertyName("hosted")]
    public bool Hosted { get; init; }

    [JsonPropertyName("order_id")]
    public string OrderId { get; init; } = string.Empty;
}

public sealed record ShamCashInvoicePaymentDto
{
    [JsonPropertyName("transaction_id")]
    [JsonConverter(typeof(ShamCashTransactionIdJsonConverter))]
    public string TransactionId { get; init; } = string.Empty;

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(ShamCashDecimalJsonConverter))]
    public decimal Amount { get; init; }

    [JsonPropertyName("currency")]
    public string Currency { get; init; } = string.Empty;

    [JsonPropertyName("occurred_at")]
    public DateTimeOffset OccurredAt { get; init; }

    [JsonPropertyName("sender_address")]
    public string? SenderAddress { get; init; }

    [JsonPropertyName("matched_by")]
    public string? MatchedBy { get; init; }
}

public sealed record ShamCashInvoiceDto
{
    [JsonPropertyName("invoice_id")]
    public string InvoiceId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("active")]
    public bool Active { get; init; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("paid_at")]
    public DateTimeOffset? PaidAt { get; init; }

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(ShamCashNullableDecimalJsonConverter))]
    public decimal? Amount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("amount_paid")]
    [JsonConverter(typeof(ShamCashNullableDecimalJsonConverter))]
    public decimal? AmountPaid { get; init; }

    [JsonPropertyName("payment_note")]
    public string? PaymentNote { get; init; }

    [JsonPropertyName("match_by")]
    public string? MatchBy { get; init; }

    [JsonPropertyName("receiver_address")]
    public string? ReceiverAddress { get; init; }

    [JsonPropertyName("receiver_name")]
    public string? ReceiverName { get; init; }

    [JsonPropertyName("store_name")]
    public string? StoreName { get; init; }

    [JsonPropertyName("payment_result")]
    public string? PaymentResult { get; init; }

    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("sender_address")]
    public string? SenderAddress { get; init; }

    [JsonPropertyName("order_id")]
    public string? OrderId { get; init; }

    [JsonPropertyName("payment_url")]
    public string? PaymentUrl { get; init; }

    [JsonPropertyName("payment")]
    public ShamCashInvoicePaymentDto? Payment { get; init; }
}

public sealed record ShamCashWebhookInvoiceBatchDto
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("invoices")]
    public List<ShamCashInvoiceDto> Invoices { get; init; } = [];
}

public sealed record ShamCashWebhookTransactionsBatchDto
{
    [JsonPropertyName("account_id")]
    public string AccountId { get; init; } = string.Empty;

    [JsonPropertyName("transactions")]
    public List<ShamCashWebhookTransactionDto> Transactions { get; init; } = [];
}

public sealed record ShamCashWebhookTransactionDto
{
    [JsonPropertyName("transaction_id")]
    [JsonConverter(typeof(ShamCashTransactionIdJsonConverter))]
    public string TransactionId { get; init; } = string.Empty;

    [JsonPropertyName("direction")]
    public string Direction { get; init; } = string.Empty;

    [JsonPropertyName("amount")]
    [JsonConverter(typeof(ShamCashDecimalJsonConverter))]
    public decimal Amount { get; init; }

    [JsonPropertyName("currency")]
    public string Currency { get; init; } = string.Empty;

    [JsonPropertyName("payment_note")]
    public string? PaymentNote { get; init; }

    [JsonPropertyName("peer_address")]
    public string? PeerAddress { get; init; }

    [JsonPropertyName("occurred_at")]
    public DateTimeOffset OccurredAt { get; init; }
}
