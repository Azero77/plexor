using System.Collections.Concurrent;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers;

public sealed class PaymentSecretResolver(
    IAmazonSimpleSystemsManagement ssmClient,
    IConfiguration configuration,
    IHostEnvironment hostEnvironment,
    IClock clock,
    ILogger<PaymentSecretResolver> logger) : IPaymentSecretResolver
{
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, CachedSecret> _cache = new(StringComparer.Ordinal);

    public async Task<ErrorOr<string>> ResolveAsync(
        string secretName,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretName))
            return Error.Validation("Payments.SecretNameInvalid", "Payment secret name is required.");

        var useConfiguration = configuration.GetValue<bool>("Payments:Secrets:UseConfiguration")
            || hostEnvironment.IsDevelopment()
            || hostEnvironment.IsEnvironment("Testing")
            || hostEnvironment.IsEnvironment("Test");

        if (useConfiguration)
        {
            var devValue = configuration[$"Payments:Secrets:{secretName}"];
            if (string.IsNullOrWhiteSpace(devValue))
            {
                logger.LogWarning("Payment secret '{SecretName}' is missing or empty in configuration.", secretName);
                return Error.Conflict("Payments.SecretUnavailable",
                    $"Payment secret '{secretName}' is not configured.");
            }
            return devValue;
        }

        var now = clock.Now;
        if (!bypassCache && _cache.TryGetValue(secretName, out var cached) && cached.ExpiresAt > now)
            return cached.Value;

        if (bypassCache)
            _cache.TryRemove(secretName, out _);

        try
        {
            var response = await ssmClient.GetParameterAsync(new GetParameterRequest
            {
                Name = secretName,
                WithDecryption = true
            }, cancellationToken);

            var secretValue = response.Parameter?.Value;
            if (string.IsNullOrWhiteSpace(secretValue))
            {
                logger.LogWarning("Payment secret '{SecretName}' resolved to an empty value.", secretName);
                return Error.Conflict("Payments.SecretUnavailable",
                    $"Payment secret '{secretName}' could not be resolved.");
            }

            var ttlSeconds = configuration.GetValue<int?>("Payments:Secrets:CacheTtlSeconds");
            var ttl = ttlSeconds is > 0 ? TimeSpan.FromSeconds(ttlSeconds.Value) : DefaultCacheTtl;
            _cache[secretName] = new CachedSecret(secretValue, now.Add(ttl));
            return secretValue;
        }
        catch (ParameterNotFoundException)
        {
            logger.LogWarning("Payment secret '{SecretName}' was not found in SSM Parameter Store.", secretName);
            return Error.Conflict("Payments.SecretUnavailable",
                $"Payment secret '{secretName}' could not be resolved.");
        }
        catch (AmazonSimpleSystemsManagementException exception)
        {
            logger.LogWarning(
                "Payment secret '{SecretName}' failed to resolve from SSM Parameter Store ({ErrorCode}).",
                secretName, exception.ErrorCode);
            return Error.Conflict("Payments.SecretUnavailable",
                $"Payment secret '{secretName}' could not be resolved.");
        }
    }

    private sealed record CachedSecret(string Value, DateTime ExpiresAt);
}
