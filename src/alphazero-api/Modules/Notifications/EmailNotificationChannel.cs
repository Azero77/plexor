namespace AlphaZero.Modules.Notifications;

public sealed class EmailNotificationChannel(IEmailSender emailSender) : INotificationChannel
{
    public string Name => "email";

    public Task SendAsync(NotificationMessage message, CancellationToken cancellationToken = default)
    {
        var email = new EmailMessage(
            IdempotencyKey: message.EventId,
            To: message.RecipientEmail,
            Subject: message.Subject,
            HtmlBody: message.HtmlBody,
            TextBody: message.TextBody,
            FromName: message.Branding.Name);

        return emailSender.SendAsync(email, cancellationToken);
    }
}
