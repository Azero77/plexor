using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace AlphaZero.Modules.Payments.Application.Webhooks;

/// <summary>
/// Deterministic pre-upload PII scrubber matching PostgreSQL "Payments".redact_sensitive_jsonb
/// plus IP address keys (ADR-0015).
/// </summary>
public static class WebhookPiiScrubber
{
    public static readonly IReadOnlySet<string> RedactedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "email",
        "name",
        "billing_details",
        "shipping_details",
        "phone",
        "last4",
        "sender_name",
        "sender_address",
        "peer_address",
        "ip",
        "ip_address",
        "client_ip"
    };

    public static string ScrubJson(string payloadJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);

        var node = JsonNode.Parse(payloadJson);
        if (node is null)
            return "null";

        ScrubNode(node);
        return node.ToJsonString();
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string BuildArchiveObjectKey(string providerName, DateTime receivedAtUtc, Guid eventId)
    {
        var provider = providerName.Trim().ToLowerInvariant();
        var utc = receivedAtUtc.Kind == DateTimeKind.Utc
            ? receivedAtUtc
            : DateTime.SpecifyKind(receivedAtUtc, DateTimeKind.Utc);
        return $"payments/webhooks/{provider}/{utc:yyyy}/{utc:MM}/{utc:dd}/{eventId:D}.json";
    }

    private static void ScrubNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                var keysToRemove = new List<string>();
                foreach (var property in obj)
                {
                    if (RedactedKeys.Contains(property.Key))
                    {
                        keysToRemove.Add(property.Key);
                        continue;
                    }

                    if (property.Value is not null)
                        ScrubNode(property.Value);
                }

                foreach (var key in keysToRemove)
                    obj.Remove(key);
                break;

            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not null)
                        ScrubNode(item);
                }
                break;
        }
    }
}
