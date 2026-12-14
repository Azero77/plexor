using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using ErrorOr;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashApiClient(
    IHttpClientFactory httpClientFactory,
    IPaymentSecretResolver secretResolver,
    ShamCashRateLimitCoordinator rateLimits,
    ILogger<ShamCashApiClient> logger)
{
    public async Task<ErrorOr<ShamCashInvoiceDto>> CreateInvoiceAsync(
        string credentialSecretName,
        string externalAccountId,
        ShamCashCreateInvoiceRequest request,
        Guid idempotencyKey,
        CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ShamCashJson.Options);
        return await SendCoreAsync<ShamCashInvoiceDto>(
            credentialSecretName,
            externalAccountId,
            RateLimitScope.None,
            () =>
            {
                var msg = new HttpRequestMessage(HttpMethod.Post, "invoices")
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };
                msg.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.ToString("D"));
                return msg;
            },
            cancellationToken);
    }

    public Task<ErrorOr<ShamCashInvoiceDto>> GetInvoiceAsync(
        string credentialSecretName,
        string externalAccountId,
        string invoiceId,
        CancellationToken cancellationToken) =>
        SendCoreAsync<ShamCashInvoiceDto>(
            credentialSecretName,
            externalAccountId,
            RateLimitScope.InvoiceRead,
            () => new HttpRequestMessage(HttpMethod.Get, $"invoices/{Uri.EscapeDataString(invoiceId)}"),
            cancellationToken);

    public Task<ErrorOr<ShamCashAccountDto>> GetAccountAsync(
        string credentialSecretName,
        string externalAccountId,
        CancellationToken cancellationToken) =>
        SendCoreAsync<ShamCashAccountDto>(
            credentialSecretName,
            externalAccountId,
            RateLimitScope.AccountRead,
            () => new HttpRequestMessage(HttpMethod.Get, $"accounts/{Uri.EscapeDataString(externalAccountId)}"),
            cancellationToken);

    public Task<ErrorOr<ShamCashBalancesDataDto>> GetBalancesAsync(
        string credentialSecretName,
        string externalAccountId,
        CancellationToken cancellationToken) =>
        SendCoreAsync<ShamCashBalancesDataDto>(
            credentialSecretName,
            externalAccountId,
            RateLimitScope.AccountRead,
            () => new HttpRequestMessage(HttpMethod.Get,
                $"balances?account_id={Uri.EscapeDataString(externalAccountId)}"),
            cancellationToken);

    public Task<ErrorOr<ShamCashTransactionsDataDto>> GetTransactionsAsync(
        string credentialSecretName,
        string externalAccountId,
        DateTime? startAtUtc,
        DateTime? endAtUtc,
        int? coinId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = new List<string> { $"account_id={Uri.EscapeDataString(externalAccountId)}" };
        if (startAtUtc is { } start)
            query.Add($"start_at={Uri.EscapeDataString(ShamCashJson.FormatIso8601WithExplicitOffset(start))}");
        if (endAtUtc is { } end)
            query.Add($"end_at={Uri.EscapeDataString(ShamCashJson.FormatIso8601WithExplicitOffset(end))}");
        if (coinId is { } coin)
            query.Add($"coin_id={coin}");
        if (limit > 0)
            query.Add($"limit={limit}");

        var relativeUri = $"transactions?{string.Join('&', query)}";
        return SendCoreAsync<ShamCashTransactionsDataDto>(
            credentialSecretName,
            externalAccountId,
            RateLimitScope.AccountRead,
            () => new HttpRequestMessage(HttpMethod.Get, relativeUri),
            cancellationToken);
    }

    private async Task<ErrorOr<TData>> SendCoreAsync<TData>(
        string credentialSecretName,
        string externalAccountId,
        RateLimitScope rateLimitScope,
        Func<HttpRequestMessage> buildRequest,
        CancellationToken cancellationToken)
    {
        IDisposable? permitLease = null;
        try
        {
            if (rateLimitScope == RateLimitScope.AccountRead)
            {
                var permit = await rateLimits.TryAcquireAccountReadAsync(externalAccountId, cancellationToken);
                if (!permit.Acquired)
                {
                    return Error.Conflict(ShamCashErrorCodes.RateLimited,
                        "ShamCash per-account read rate limit or cooldown is active.");
                }

                permitLease = permit.Lease;
            }
            else if (rateLimitScope == RateLimitScope.InvoiceRead)
            {
                var check = rateLimits.TryCheckInvoiceRead(externalAccountId);
                if (!check.Allowed)
                {
                    return Error.Conflict(ShamCashErrorCodes.RateLimited,
                        "ShamCash Retry-After cooldown is active for this account.");
                }
            }

            var tokenResult = await secretResolver.ResolveAsync(
                credentialSecretName, bypassCache: false, cancellationToken);
            if (tokenResult.IsError)
                return tokenResult.Errors;

            var attemptResult = await ExecuteHttpOnceAsync(buildRequest, tokenResult.Value, cancellationToken);
            if (attemptResult.IsError)
                return attemptResult.Errors;

            var response = attemptResult.Value;
            ErrorOr<TData> parsed;
            try
            {
                parsed = await ParseResponseAsync<TData>(response, externalAccountId, cancellationToken);
            }
            finally
            {
                response.Dispose();
            }

            if (parsed.IsError && string.Equals(parsed.FirstError.Code, ShamCashErrorCodes.AuthenticationFailed, StringComparison.Ordinal))
            {
                var refreshedToken = await secretResolver.ResolveAsync(
                    credentialSecretName, bypassCache: true, cancellationToken);
                if (refreshedToken.IsError)
                    return refreshedToken.Errors;

                var retryResult = await ExecuteHttpOnceAsync(buildRequest, refreshedToken.Value, cancellationToken);
                if (retryResult.IsError)
                    return retryResult.Errors;

                using var retryResponse = retryResult.Value;
                return await ParseResponseAsync<TData>(retryResponse, externalAccountId, cancellationToken);
            }

            return parsed;
        }
        finally
        {
            permitLease?.Dispose();
        }
    }

    private async Task<ErrorOr<HttpResponseMessage>> ExecuteHttpOnceAsync(
        Func<HttpRequestMessage> buildRequest,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(ShamCashHttpClientNames.ClientName);
        using var request = buildRequest();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            return await client.SendAsync(request, cancellationToken);
        }
        catch (BrokenCircuitException ex)
        {
            logger.LogWarning(ex, "ShamCash circuit breaker is open for {Method} {Path}.",
                request.Method, request.RequestUri);
            return Error.Conflict(ShamCashErrorCodes.CircuitOpen, "ShamCash upstream circuit breaker is open.");
        }
        catch (TimeoutRejectedException ex)
        {
            logger.LogWarning(ex, "ShamCash request timed out for {Method} {Path}.",
                request.Method, request.RequestUri);
            return Error.Conflict(ShamCashErrorCodes.Timeout, "ShamCash upstream request timed out.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "ShamCash transport error for {Method} {Path}.",
                request.Method, request.RequestUri);
            return Error.Conflict(ShamCashErrorCodes.TransientUnavailable, "ShamCash upstream transport failed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error.Conflict(ShamCashErrorCodes.Timeout, "ShamCash upstream request timed out.");
        }
    }

    private async Task<ErrorOr<TData>> ParseResponseAsync<TData>(
        HttpResponseMessage response,
        string externalAccountId,
        CancellationToken cancellationToken)
    {
        var rawContent = await response.Content.ReadAsStringAsync(cancellationToken);

        ShamCashEnvelope<TData>? envelope = null;
        if (!string.IsNullOrWhiteSpace(rawContent))
        {
            try
            {
                envelope = JsonSerializer.Deserialize<ShamCashEnvelope<TData>>(rawContent, ShamCashJson.Options);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "ShamCash returned unparseable JSON ({StatusCode}).", (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    RecordRateLimitCooldown(response, externalAccountId);
                    return Error.Conflict(ShamCashErrorCodes.RateLimited, "ShamCash rate limit exceeded.");
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return Error.Conflict(ShamCashErrorCodes.AuthenticationFailed,
                        "ShamCash authentication failed.");
                }

                if ((int)response.StatusCode >= 500)
                    return Error.Conflict(ShamCashErrorCodes.TransientUnavailable, "ShamCash upstream returned an invalid 5xx payload.");
                return Error.Conflict(ShamCashErrorCodes.InvalidResponse, "ShamCash returned an invalid JSON payload.");
            }
        }

        if (envelope is null)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                RecordRateLimitCooldown(response, externalAccountId);
                return Error.Conflict(ShamCashErrorCodes.RateLimited, "ShamCash rate limit exceeded.");
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Error.Conflict(ShamCashErrorCodes.AuthenticationFailed,
                    "ShamCash authentication failed.");
            }

            return (int)response.StatusCode >= 500
                ? Error.Conflict(ShamCashErrorCodes.TransientUnavailable, "ShamCash upstream returned an empty error response.")
                : Error.Conflict(ShamCashErrorCodes.InvalidResponse, "ShamCash returned an empty response.");
        }

        if (string.Equals(envelope.Code, ShamCashErrorCodes.WireRateLimitExceeded, StringComparison.OrdinalIgnoreCase)
            || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            RecordRateLimitCooldown(response, externalAccountId);
            var detail = string.IsNullOrWhiteSpace(envelope.Message)
                ? "ShamCash rate limit exceeded."
                : envelope.Message;
            return Error.Conflict(ShamCashErrorCodes.RateLimited, detail);
        }

        if (string.Equals(envelope.Status, "error", StringComparison.OrdinalIgnoreCase) || !response.IsSuccessStatusCode)
        {
            return MapProviderError(envelope.Code, envelope.Message, response.StatusCode);
        }

        if (envelope.Data is null)
        {
            return Error.Conflict(ShamCashErrorCodes.InvalidResponse, "ShamCash success envelope omitted data.");
        }

        return envelope.Data;
    }

    private void RecordRateLimitCooldown(HttpResponseMessage response, string externalAccountId)
    {
        var retryAfter = ShamCashHttpClientExtensions.TryGetRetryAfterDelay(response, out var parsedDelay)
            ? parsedDelay
            : TimeSpan.FromSeconds(5);
        rateLimits.RecordRetryAfter(externalAccountId, retryAfter);
    }

    private static Error MapProviderError(string? code, string? message, HttpStatusCode statusCode)
    {
        var detail = string.IsNullOrWhiteSpace(message)
            ? $"ShamCash rejected the request ({code ?? statusCode.ToString()})."
            : message;

        return code switch
        {
            ShamCashErrorCodes.WireValidationError => Error.Validation(ShamCashErrorCodes.ContractValidationError, detail),
            ShamCashErrorCodes.WirePaymentNoteInUse => Error.Conflict(ShamCashErrorCodes.ContractPaymentNoteInUse, detail),
            ShamCashErrorCodes.WireIdempotencyConflict => Error.Conflict(ShamCashErrorCodes.ContractIdempotencyConflict, detail),
            ShamCashErrorCodes.WireInvoiceNotFound => Error.NotFound(ShamCashErrorCodes.InvoiceNotFound, detail),
            ShamCashErrorCodes.WireAuthInvalid or ShamCashErrorCodes.WireAuthMissing =>
                Error.Conflict(ShamCashErrorCodes.AuthenticationFailed, detail),
            ShamCashErrorCodes.WireSessionExpired => Error.Conflict(ShamCashErrorCodes.SessionExpired, detail),
            ShamCashErrorCodes.WireSubscriptionUnavailable => Error.Conflict(ShamCashErrorCodes.SubscriptionUnavailable, detail),
            ShamCashErrorCodes.WirePaidSubscriptionRequired => Error.Conflict(ShamCashErrorCodes.PaidSubscriptionRequired, detail),
            ShamCashErrorCodes.WireReceiverAddressUnavailable => Error.Conflict(ShamCashErrorCodes.ReceiverAddressUnavailable, detail),
            ShamCashErrorCodes.WireRateLimitExceeded => Error.Conflict(ShamCashErrorCodes.RateLimited, detail),
            ShamCashErrorCodes.WireFetchFailed or ShamCashErrorCodes.WireUpstreamUnavailable or ShamCashErrorCodes.WireInternalError =>
                Error.Conflict(ShamCashErrorCodes.TransientUnavailable, detail),
            "FORBIDDEN" or "API_MANAGEMENT_DISABLED" or "NOT_FOUND" or "ACCOUNT_NOT_FOUND"
                or "ADDRESS_NOT_FOUND" or "SENDER_ALREADY_AWAITED" or "INVOICE_VERIFICATION_CLOSED"
                or "UNSAFE_WEBHOOK_DESTINATION" or "ACCOUNT_LOOKUP_UNAVAILABLE" =>
                Error.Conflict(ShamCashErrorCodes.FromWireCode(code), detail),
            _ when statusCode == HttpStatusCode.Unauthorized =>
                Error.Conflict(ShamCashErrorCodes.AuthenticationFailed, detail),
            _ when (int)statusCode >= 500 => Error.Conflict(ShamCashErrorCodes.TransientUnavailable, detail),
            _ when !string.IsNullOrWhiteSpace(code) => Error.Conflict(ShamCashErrorCodes.FromWireCode(code), detail),
            _ => Error.Conflict(ShamCashErrorCodes.ProviderError, detail)
        };
    }

    private enum RateLimitScope
    {
        None,
        AccountRead,
        InvoiceRead
    }
}
