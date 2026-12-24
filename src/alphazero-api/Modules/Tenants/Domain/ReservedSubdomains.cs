namespace AlphaZero.Modules.Tenants.Domain;

/// <summary>
/// Platform-critical and reserved subdomain labels that cannot be claimed during tenant creation.
/// Exact-match lowercase labels compared after <see cref="Tenant.NormalizeSubdomain"/>.
/// </summary>
public static class ReservedSubdomains
{
    public const string ErrorCode = "Tenant.SubdomainReserved";

    private static readonly HashSet<string> ReservedLabels = new(StringComparer.Ordinal)
    {
        "alphazero", "www", "api", "app", "admin", "auth", "idsrv", "login", "sso", "oauth",
        "cdn", "static", "assets", "media", "files", "docs", "status", "health", "metrics",
        "mail", "smtp", "imap", "pop", "ftp", "ns1", "ns2", "dns",
        "support", "help", "billing", "payments", "checkout", "webhooks",
        "staging", "dev", "test", "demo", "sandbox", "preview",
        "platform", "system", "root", "internal", "public", "global",
        "about", "blog", "legal", "privacy", "terms", "contact", "marketing", "web"
    };

    public static IReadOnlySet<string> All => ReservedLabels;

    public static bool IsReserved(string? subdomain) =>
        !string.IsNullOrWhiteSpace(subdomain) &&
        ReservedLabels.Contains(Tenant.NormalizeSubdomain(subdomain));
}
