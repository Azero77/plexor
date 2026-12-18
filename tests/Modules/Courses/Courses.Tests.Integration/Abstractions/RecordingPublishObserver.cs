using System.Collections.Concurrent;
using System.Text.Json;
using MassTransit;
using MassTransit.Serialization;

namespace Courses.Tests.Integration.Abstractions;

/// <summary>
/// Test-host publish/send observer (mirrors the fake-policy-evaluator precedent): connected to the
/// in-memory module bus by tests so they can assert external bus behavior of lifecycle events
/// whether dispatched directly via <see cref="IPublishEndpoint"/> or asynchronously through the
/// EF Core Bus Outbox (<see cref="ISendEndpoint"/>).
/// </summary>
public class RecordingPublishObserver : IPublishObserver, ISendObserver
{
    public static readonly ConcurrentQueue<object> Messages = new();
    private static readonly ConcurrentDictionary<Guid, byte> SeenMessageIds = new();

    public static void Clear()
    {
        Messages.Clear();
        SeenMessageIds.Clear();
    }

    public static ConnectHandle ConnectOnce(IBus bus)
    {
        Clear();
        var observer = new RecordingPublishObserver();
        return new CompositeConnectHandle(
            bus.ConnectPublishObserver(observer),
            bus.ConnectSendObserver(observer));
    }

    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new(JsonSerializerDefaults.Web);

    private static void Record(Guid? messageId, object? message)
    {
        if (message is null)
            return;

        if (messageId is { } id && !SeenMessageIds.TryAdd(id, 0))
            return;

        Messages.Enqueue(message);
    }

    private static object? UnwrapOutboxMessage<T>(SendContext<T> context) where T : class
    {
        if (context.Message is not SerializedMessageBody)
            return context.Message;

        var rawBody = context.Serializer?.GetMessageBody(context)?.GetString();
        if (string.IsNullOrWhiteSpace(rawBody))
            return null;

        using var doc = JsonDocument.Parse(rawBody);
        if (!doc.RootElement.TryGetProperty("messageType", out var messageTypes) ||
            messageTypes.ValueKind != JsonValueKind.Array ||
            !doc.RootElement.TryGetProperty("message", out var payload))
        {
            return null;
        }

        foreach (var typeEntry in messageTypes.EnumerateArray())
        {
            var urn = typeEntry.GetString();
            var clrType = ResolveMessageUrn(urn);
            if (clrType is not null)
                return payload.Deserialize(clrType, EnvelopeJsonOptions);
        }

        return null;
    }

    private static Type? ResolveMessageUrn(string? urn)
    {
        const string prefix = "urn:message:";
        if (string.IsNullOrEmpty(urn) || !urn.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var typePart = urn[prefix.Length..].Replace(':', '.');
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.FullName?.StartsWith("AlphaZero", StringComparison.Ordinal) != true)
                continue;

            var match = assembly.GetType(typePart, throwOnError: false);
            if (match is not null)
                return match;
        }

        return null;
    }

    public Task PrePublish<T>(PublishContext<T> context) where T : class
    {
        Record(context.MessageId, context.Message);
        return Task.CompletedTask;
    }

    public Task PostPublish<T>(PublishContext<T> context) where T : class => Task.CompletedTask;

    public Task PublishFault<T>(PublishContext<T> context, Exception exception) where T : class => Task.CompletedTask;

    public Task PreSend<T>(SendContext<T> context) where T : class
    {
        Record(context.MessageId, UnwrapOutboxMessage(context));
        return Task.CompletedTask;
    }

    public Task PostSend<T>(SendContext<T> context) where T : class => Task.CompletedTask;

    public Task SendFault<T>(SendContext<T> context, Exception exception) where T : class => Task.CompletedTask;

    private sealed class CompositeConnectHandle(params ConnectHandle[] handles) : ConnectHandle
    {
        public void Disconnect()
        {
            foreach (var handle in handles)
                handle.Disconnect();
        }

        public void Dispose()
        {
            foreach (var handle in handles)
                handle.Dispose();
        }
    }
}
