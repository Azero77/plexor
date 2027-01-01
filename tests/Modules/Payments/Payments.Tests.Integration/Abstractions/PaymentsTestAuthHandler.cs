using System.Security.Claims;
using System.Text.Encodings.Web;
using AlphaZero.Shared.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Payments.Tests.Integration.Abstractions;

public sealed class PaymentsTestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.Request.Headers.ContainsKey("X-Test-Anonymous"))
            return Task.FromResult(AuthenticateResult.NoResult());

        var userId = Context.Request.Headers.TryGetValue("X-Test-User-Id", out var pinnedUserId)
            ? pinnedUserId.ToString()
            : Guid.NewGuid().ToString();

        var authMethod = Context.Request.Headers.TryGetValue("X-Test-Auth-Method", out var methodHeader)
            ? methodHeader.ToString()
            : "TenantUser";

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new("sub", userId),
            new("name", "Payments Test User"),
            new("auth_method", authMethod),
            new("sid", Guid.NewGuid().ToString())
        };

        if (!string.Equals(authMethod, "Principal", StringComparison.OrdinalIgnoreCase))
            claims.Add(new Claim(CustomClaimTypes.IdentityId, "test-identity"));
        else
            claims.Add(new Claim(CustomClaimTypes.PrincipalScope, "az:*:*:*"));

        if (Context.Request.Headers.TryGetValue("X-Test-Tenant-Id", out var pinnedTenantId)
            && !string.IsNullOrWhiteSpace(pinnedTenantId))
        {
            claims.Add(new Claim("tid", pinnedTenantId.ToString()));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "TestScheme")));
    }
}
