namespace AlphaZero.Shared.Security;

public class CloudflareSettings
{
    public const string SectionName = "Cloudflare";

    /// <summary>
    /// HMAC-SHA256 Secret key for signing edge video capability tokens.
    /// Must match the HMAC_SECRET in Cloudflare Worker video-auth-worker.js.
    /// </summary>
    public string VideoHmacSecret { get; set; } = "dev-cloudflare-video-hmac-secret-alphazero-default-change-in-prod-min32!";

    /// <summary>
    /// Base cookie domain (e.g., ".alphazero.academy"). In local dev, leave null/empty.
    /// </summary>
    public string? CookieDomain { get; set; } = null;

    /// <summary>
    /// Default token validity in hours. Default: 0.25 hours (15 minutes).
    /// </summary>
    public double TokenTtlHours { get; set; } = 0.25;

    /// <summary>
    /// Whether edge capability cookies require the Secure flag. Default: true.
    /// </summary>
    public bool Secure { get; set; } = true;

    /// <summary>
    /// Dedicated HMAC-SHA256 Secret key for signing internal capability playback tickets.
    /// Cryptographically isolated from the CDN edge worker VideoHmacSecret.
    /// </summary>
    public string PlaybackTicketSecret { get; set; } = "dev-playback-ticket-secret-alphazero-default-change-in-prod-min32!";

    /// <summary>
    /// Default capability playback ticket validity in seconds. Default: 120s.
    /// </summary>
    public int PlaybackTicketTtlSeconds { get; set; } = 120;
}
