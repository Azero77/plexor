using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public readonly record struct ShamCashRateLimitPermit(
    bool Acquired,
    RateLimitLease? Lease,
    TimeSpan? RetryAfter);

public readonly record struct ShamCashCooldownCheck(
    bool Allowed,
    TimeSpan? RetryAfter);

/// <summary>
/// Coordinates per-account_id sliding-window read budgets (&lt;= 6 req/min) and shared 429 Retry-After cooldowns.
/// </summary>
public sealed class ShamCashRateLimitCoordinator(ShamCashOptions options, IClock clock) : IDisposable
{
    private readonly ConcurrentDictionary<string, AccountLimiterState> _accounts = new(StringComparer.Ordinal);
    private readonly int _permitLimit = Math.Clamp(options.ReadBudgetPerMinute, 1, 6);
    private readonly TimeSpan _window = TimeSpan.FromSeconds(Math.Max(1, options.ReadWindowSeconds));

    public async ValueTask<ShamCashRateLimitPermit> TryAcquireAccountReadAsync(
        string accountId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            throw new ArgumentException("ShamCash account_id is required.", nameof(accountId));

        var state = GetOrCreateState(accountId);
        var cooldown = GetRemainingCooldown(state);
        if (cooldown is not null)
            return new ShamCashRateLimitPermit(false, null, cooldown);

        var lease = await state.Limiter.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired)
        {
            var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var meta)
                ? meta
                : TimeSpan.FromSeconds(10);
            lease.Dispose();
            return new ShamCashRateLimitPermit(false, null, retryAfter);
        }

        return new ShamCashRateLimitPermit(true, lease, null);
    }

    public ShamCashCooldownCheck TryCheckInvoiceRead(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return new ShamCashCooldownCheck(true, null);

        var state = GetOrCreateState(accountId);
        var cooldown = GetRemainingCooldown(state);
        return cooldown is null
            ? new ShamCashCooldownCheck(true, null)
            : new ShamCashCooldownCheck(false, cooldown);
    }

    public void RecordRetryAfter(string accountId, TimeSpan retryAfter)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return;

        var effectiveDelay = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(5);
        var until = PaymentTimestamps.NormalizeUtc(clock.Now).Add(effectiveDelay);
        var state = GetOrCreateState(accountId);

        lock (state.CooldownLock)
        {
            if (state.RetryAfterUntil is null || until > state.RetryAfterUntil.Value)
                state.RetryAfterUntil = until;
        }
    }

    public DateTime? GetCooldownUntil(string accountId)
    {
        if (!_accounts.TryGetValue(accountId, out var state))
            return null;

        lock (state.CooldownLock)
        {
            return state.RetryAfterUntil;
        }
    }

    private TimeSpan? GetRemainingCooldown(AccountLimiterState state)
    {
        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        lock (state.CooldownLock)
        {
            if (state.RetryAfterUntil is null)
                return null;

            if (state.RetryAfterUntil.Value <= now)
            {
                state.RetryAfterUntil = null;
                return null;
            }

            return state.RetryAfterUntil.Value - now;
        }
    }

    private AccountLimiterState GetOrCreateState(string accountId) =>
        _accounts.GetOrAdd(accountId, _ => new AccountLimiterState(new SlidingWindowRateLimiter(
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = _permitLimit,
                Window = _window,
                SegmentsPerWindow = 6,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            })));

    public void Dispose()
    {
        foreach (var state in _accounts.Values)
            state.Limiter.Dispose();
        _accounts.Clear();
    }

    private sealed class AccountLimiterState(SlidingWindowRateLimiter limiter)
    {
        public SlidingWindowRateLimiter Limiter { get; } = limiter;
        public object CooldownLock { get; } = new();
        public DateTime? RetryAfterUntil { get; set; }
    }
}
