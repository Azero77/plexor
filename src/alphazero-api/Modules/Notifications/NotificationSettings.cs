namespace AlphaZero.Modules.Notifications;

public sealed class EmailSettings
{
    public const string SectionName = "EmailSettings";

    public string ResendApiKey { get; set; } = string.Empty;
    public string FromAddress { get; set; } = "notifications@alphazero.academy";
    public string BaseUrl { get; set; } = "https://api.resend.com";
}

public sealed class KeycloakAdminSettings
{
    public const string SectionName = "KeycloakAdmin";

    public string Authority { get; set; } = string.Empty;
    public string AdminBaseUrl { get; set; } = string.Empty;
    public string Realm { get; set; } = "alpha-zero";
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public int CacheTtlSeconds { get; set; } = 300;
}

public static class NotificationRetryPolicy
{
    public static readonly TimeSpan[] Intervals =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
    ];
}
