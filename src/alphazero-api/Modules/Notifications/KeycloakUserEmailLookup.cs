using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AlphaZero.Modules.Notifications;

/// <summary>
/// Resolves a GlobalUser's email directly from Keycloak Admin API with a short-TTL memory cache.
/// Keeps Keycloak as the single source of truth for student/global email (ADR-0019 D4.1).
/// </summary>
public sealed class KeycloakUserEmailLookup(
    HttpClient httpClient,
    IMemoryCache cache,
    IOptions<KeycloakAdminSettings> options,
    ILogger<KeycloakUserEmailLookup> logger) : IKeycloakUserEmailLookup
{
    private const string TokenCacheKey = "notifications:keycloak-admin-token";

    public async Task<string?> GetEmailByGlobalUserIdAsync(string globalUserId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(globalUserId))
            return null;

        var cacheKey = $"notifications:kc-email:{globalUserId}";
        if (cache.TryGetValue<string>(cacheKey, out var cachedEmail) && !string.IsNullOrWhiteSpace(cachedEmail))
        {
            return cachedEmail;
        }

        var settings = options.Value;
        var baseUrl = ResolveAdminBaseUrl(settings);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(settings.Realm))
        {
            logger.LogWarning(
                "Keycloak admin lookup is not configured; cannot resolve email for global user {GlobalUserId}.",
                globalUserId);
            return null;
        }

        var accessToken = await GetAccessTokenAsync(settings, cancellationToken);
        var userUrl = $"{baseUrl.TrimEnd('/')}/admin/realms/{Uri.EscapeDataString(settings.Realm)}/users/{Uri.EscapeDataString(globalUserId)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, userUrl);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogWarning("Keycloak user {GlobalUserId} was not found.", globalUserId);
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Keycloak user lookup failed with status {StatusCode} for global user {GlobalUserId}.",
                (int)response.StatusCode,
                globalUserId);
            throw new HttpRequestException(
                $"Keycloak user lookup failed with status code {(int)response.StatusCode}.",
                inner: null,
                statusCode: response.StatusCode);
        }

        var user = await response.Content.ReadFromJsonAsync<KeycloakUserRepresentation>(cancellationToken: cancellationToken);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            return null;
        }

        var ttl = TimeSpan.FromSeconds(Math.Max(1, settings.CacheTtlSeconds));
        cache.Set(cacheKey, user.Email, ttl);
        return user.Email;
    }

    private async Task<string?> GetAccessTokenAsync(KeycloakAdminSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.ClientId) || string.IsNullOrWhiteSpace(settings.ClientSecret))
            return null;

        if (cache.TryGetValue<string>(TokenCacheKey, out var cachedToken) && !string.IsNullOrWhiteSpace(cachedToken))
            return cachedToken;

        var tokenEndpoint = ResolveTokenEndpoint(settings);
        if (string.IsNullOrWhiteSpace(tokenEndpoint))
            return null;

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ClientId,
                ["client_secret"] = settings.ClientSecret
            })
        };

        using var response = await httpClient.SendAsync(tokenRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Keycloak admin token request failed with status code {(int)response.StatusCode}.",
                inner: null,
                statusCode: response.StatusCode);
        }

        var token = await response.Content.ReadFromJsonAsync<KeycloakTokenResponse>(cancellationToken: cancellationToken);
        if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            return null;

        var expiresIn = Math.Max(30, token.ExpiresIn - 30);
        cache.Set(TokenCacheKey, token.AccessToken, TimeSpan.FromSeconds(expiresIn));
        return token.AccessToken;
    }

    private static string ResolveAdminBaseUrl(KeycloakAdminSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.AdminBaseUrl))
            return settings.AdminBaseUrl;

        if (!string.IsNullOrWhiteSpace(settings.Authority) && Uri.TryCreate(settings.Authority, UriKind.Absolute, out var authorityUri))
            return $"{authorityUri.Scheme}://{authorityUri.Authority}";

        return string.Empty;
    }

    private static string ResolveTokenEndpoint(KeycloakAdminSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Authority))
            return $"{settings.Authority.TrimEnd('/')}/protocol/openid-connect/token";

        var baseUrl = ResolveAdminBaseUrl(settings);
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(settings.Realm))
            return string.Empty;

        return $"{baseUrl.TrimEnd('/')}/realms/{Uri.EscapeDataString(settings.Realm)}/protocol/openid-connect/token";
    }

    private sealed record KeycloakUserRepresentation(
        [property: JsonPropertyName("email")] string? Email);

    private sealed record KeycloakTokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
