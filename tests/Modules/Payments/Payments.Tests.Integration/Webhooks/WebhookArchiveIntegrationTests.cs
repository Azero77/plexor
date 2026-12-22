using System.Text;
using System.Text.Json.Nodes;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Payments.Tests.Integration.Webhooks;

public sealed class WebhookArchiveIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer? _postgres = BuildContainerIfNeeded();
    private string ConnectionString => Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING")
                                      ?? _postgres!.GetConnectionString();

    public async Task InitializeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.StartAsync();
        }
        else
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("DROP SCHEMA IF EXISTS \"Payments\" CASCADE;", connection);
            await command.ExecuteNonQueryAsync();
        }

        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING")))
            return null;

        return new PostgreSqlBuilder()
            .WithImage("postgres:16.1-alpine3.19")
            .WithDatabase("payments_test")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
    }

    [Fact]
    public async Task Redact_webhook_pii_is_hot_only_and_never_modifies_archived_manifests()
    {
        var userId = Guid.CreateVersion7();
        var actorId = Guid.CreateVersion7();
        var hotEventId = Guid.CreateVersion7();
        var archivedEventId = Guid.CreateVersion7();
        var contentHash = WebhookPiiScrubber.ComputeSha256Hex("""{"id":"evt_archived"}"""u8);
        var rawHash = WebhookPiiScrubber.ComputeSha256Hex("""{"id":"evt_archived","email":"a@b.com"}"""u8);
        var hotPayload = $$"""{"id":"evt_hot","userId":"{{userId}}","email":"hot@example.com","name":"Hot User","amount":1500}""";

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();

        // 'stripe' provider is seeded by InitialPayments migration.

        // Insert Hot webhook event + payload containing user PII
        await ExecAsync(connection,
            """
            INSERT INTO "Payments"."WebhookEvents"
                ("Id", "ProviderName", "ExternalEventId", "EventType", "SignatureVerified", "Environment", "DeliveryCount", "ReceivedAt")
            VALUES
                (@id, 'stripe', @ext, 'payment_intent.succeeded', true, 'Test', 1, now() - interval '5 days');
            INSERT INTO "Payments"."WebhookEventPayloads" ("EventId", "Payload", "ArchiveState")
            VALUES (@id, @payload::jsonb, 'Hot');
            """,
            ("id", hotEventId),
            ("ext", $"evt_hot_{hotEventId:N}"),
            ("payload", hotPayload));

        // Insert Archived webhook event + manifest (Payload IS NULL)
        await ExecAsync(connection,
            """
            INSERT INTO "Payments"."WebhookEvents"
                ("Id", "ProviderName", "ExternalEventId", "EventType", "SignatureVerified", "Environment", "DeliveryCount", "ReceivedAt")
            VALUES
                (@id, 'stripe', @ext, 'payment_intent.succeeded', true, 'Test', 1, now() - interval '45 days');
            INSERT INTO "Payments"."WebhookEventPayloads"
                ("EventId", "Payload", "ArchiveObjectKey", "ContentHash", "RawContentHash", "ArchiveState", "ArchivedAt")
            VALUES
                (@id, NULL, @key, @contentHash, @rawHash, 'Archived', now() - interval '15 days');
            """,
            ("id", archivedEventId),
            ("ext", $"evt_arch_{archivedEventId:N}"),
            ("key", $"payments/webhooks/stripe/2026/11/01/{archivedEventId:D}.json"),
            ("contentHash", contentHash),
            ("rawHash", rawHash));

        // Execute hot-only PII erasure function
        await using (var cmd = new NpgsqlCommand("SELECT \"Payments\".redact_webhook_pii(@u, @a);", connection))
        {
            cmd.Parameters.AddWithValue("u", userId);
            cmd.Parameters.AddWithValue("a", actorId);
            var runId = await cmd.ExecuteScalarAsync();
            runId.Should().BeOfType<Guid>();
        }

        // Verify Hot row became Redacted with PII stripped
        await using (var cmd = new NpgsqlCommand(
            """SELECT "ArchiveState", "Payload"::text FROM "Payments"."WebhookEventPayloads" WHERE "EventId" = @id;""",
            connection))
        {
            cmd.Parameters.AddWithValue("id", hotEventId);
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("Redacted");
            var payload = reader.GetString(1);
            payload.Should().NotContain("hot@example.com");
            payload.Should().NotContain("Hot User");
            payload.Should().Contain("1500");
        }

        // Verify Archived row is completely untouched
        await using (var cmd = new NpgsqlCommand(
            """SELECT "ArchiveState", "Payload", "ContentHash", "RawContentHash", "RedactedAt" FROM "Payments"."WebhookEventPayloads" WHERE "EventId" = @id;""",
            connection))
        {
            cmd.Parameters.AddWithValue("id", archivedEventId);
            await using var reader = await cmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("Archived");
            reader.IsDBNull(1).Should().BeTrue();
            reader.GetString(2).Should().Be(contentHash);
            reader.GetString(3).Should().Be(rawHash);
            reader.IsDBNull(4).Should().BeTrue();
        }
    }

    [Fact]
    public async Task Webhook_payload_lifecycle_supports_revert_to_hot_preserving_raw_hash_and_matches_sql_scrubber()
    {
        var eventId = Guid.CreateVersion7();
        const string sampleJson = """{"id":"evt_p","email":"p@example.com","name":"P","billing_details":{"x":1},"shipping_details":{"y":2},"phone":"123","card":{"last4":"4242","brand":"visa"},"sender_name":"S","sender_address":"SA","peer_address":"PA","amount":900}""";
        var rawHash = WebhookPiiScrubber.ComputeSha256Hex(Encoding.UTF8.GetBytes(sampleJson));
        var scrubbedCSharp = WebhookPiiScrubber.ScrubJson(sampleJson);
        var scrubbedHash = WebhookPiiScrubber.ComputeSha256Hex(Encoding.UTF8.GetBytes(scrubbedCSharp));

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();

        // Parity check against PostgreSQL redact_sensitive_jsonb
        string? scrubbedSql;
        await using (var cmd = new NpgsqlCommand(
            """SELECT "Payments".redact_sensitive_jsonb(@j::jsonb)::text;""", connection))
        {
            cmd.Parameters.AddWithValue("j", sampleJson);
            scrubbedSql = (string?)await cmd.ExecuteScalarAsync();
        }

        JsonNode.DeepEquals(JsonNode.Parse(scrubbedCSharp), JsonNode.Parse(scrubbedSql!))
            .Should().BeTrue("WebhookPiiScrubber must match SQL redact_sensitive_jsonb for all shared keys");

        await ExecAsync(connection,
            """
            INSERT INTO "Payments"."WebhookEvents"
                ("Id", "ProviderName", "ExternalEventId", "EventType", "SignatureVerified", "Environment", "DeliveryCount", "ReceivedAt")
            VALUES
                (@id, 'stripe', @ext, 'payment_intent.succeeded', true, 'Test', 1, now() - interval '35 days');
            INSERT INTO "Payments"."WebhookEventPayloads" ("EventId", "Payload", "ArchiveState")
            VALUES (@id, @payload::jsonb, 'Hot');
            """,
            ("id", eventId),
            ("ext", $"evt_lc_{eventId:N}"),
            ("payload", sampleJson));

        // Hot -> Uploading stamping RawContentHash
        await ExecAsync(connection,
            """
            UPDATE "Payments"."WebhookEventPayloads"
               SET "ArchiveState" = 'Uploading', "LastArchiveAttemptAt" = now(), "RawContentHash" = @rawHash
             WHERE "EventId" = @id;
            """,
            ("id", eventId), ("rawHash", rawHash));

        // Uploading -> Hot preserving RawContentHash and Payload
        await ExecAsync(connection,
            """
            UPDATE "Payments"."WebhookEventPayloads"
               SET "ArchiveState" = 'Hot'
             WHERE "EventId" = @id;
            """,
            ("id", eventId));

        // Hot -> Uploading -> Archived
        await ExecAsync(connection,
            """
            UPDATE "Payments"."WebhookEventPayloads"
               SET "ArchiveState" = 'Uploading', "LastArchiveAttemptAt" = now()
             WHERE "EventId" = @id;
            UPDATE "Payments"."WebhookEventPayloads"
               SET "ArchiveState" = 'Archived', "Payload" = NULL, "ArchiveObjectKey" = @key, "ContentHash" = @hash, "ArchivedAt" = now()
             WHERE "EventId" = @id;
            """,
            ("id", eventId),
            ("key", WebhookPiiScrubber.BuildArchiveObjectKey("stripe", DateTime.UtcNow.AddDays(-35), eventId)),
            ("hash", scrubbedHash));

        // Attempt to mutate RawContentHash must fail
        var act = async () => await ExecAsync(connection,
            """
            UPDATE "Payments"."WebhookEventPayloads"
               SET "RawContentHash" = @other
             WHERE "EventId" = @id;
            """,
            ("id", eventId), ("other", new string('a', 64)));

        await act.Should().ThrowAsync<PostgresException>();
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}
