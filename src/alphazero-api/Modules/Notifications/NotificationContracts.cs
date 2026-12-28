namespace AlphaZero.Modules.Notifications;

public sealed record TenantBranding(
    string Name,
    string? LogoUrl,
    string PrimaryColor)
{
    public static readonly TenantBranding PlatformDefault = new("AlphaZero", null, "#111827");
}

public sealed record NotificationMessage(
    Guid EventId,
    Guid TenantId,
    string RecipientEmail,
    string Subject,
    string HtmlBody,
    string TextBody,
    TenantBranding Branding,
    string EventType);

public sealed record EmailMessage(
    Guid IdempotencyKey,
    string To,
    string Subject,
    string HtmlBody,
    string TextBody,
    string? FromName = null);

public interface INotificationChannel
{
    string Name { get; }
    Task SendAsync(NotificationMessage message, CancellationToken cancellationToken = default);
}

public interface INotificationDispatcher
{
    Task DispatchAsync(NotificationMessage message, CancellationToken cancellationToken = default);
}

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

public interface IKeycloakUserEmailLookup
{
    Task<string?> GetEmailByGlobalUserIdAsync(string globalUserId, CancellationToken cancellationToken = default);
}

public interface ITenantBrandingLookup
{
    Task<TenantBranding> GetBrandingAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

public interface IRecipientEmailResolver
{
    Task<string?> ResolveStudentEmailAsync(Guid tenantId, Guid studentId, CancellationToken cancellationToken = default);
    Task<string?> ResolveSubmitterEmailAsync(Guid tenantId, Guid? submitterId, CancellationToken cancellationToken = default);
}
