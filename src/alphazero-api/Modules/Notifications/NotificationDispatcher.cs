using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Notifications;

public sealed class NotificationDispatcher(
    IEnumerable<INotificationChannel> channels,
    ILogger<NotificationDispatcher> logger) : INotificationDispatcher
{
    public async Task DispatchAsync(NotificationMessage message, CancellationToken cancellationToken = default)
    {
        foreach (var channel in channels)
        {
            await channel.SendAsync(message, cancellationToken);
            logger.LogInformation(
                "Dispatched notification {EventType} ({EventId}) for tenant {TenantId} via channel {Channel}.",
                message.EventType,
                message.EventId,
                message.TenantId,
                channel.Name);
        }
    }
}
