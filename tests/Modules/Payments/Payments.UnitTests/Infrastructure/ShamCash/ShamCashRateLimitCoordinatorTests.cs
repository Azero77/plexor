using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Shared.Domain;
using FluentAssertions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashRateLimitCoordinatorTests
{
    [Fact]
    public async Task Enforces_sliding_window_budget_per_account_id_independently()
    {
        var clock = new MutableClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
        var options = new ShamCashOptions { ReadBudgetPerMinute = 5, ReadWindowSeconds = 60 };
        using var coordinator = new ShamCashRateLimitCoordinator(options, clock);

        for (var i = 0; i < 5; i++)
        {
            var permit = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
            permit.Acquired.Should().BeTrue($"request {i + 1} is within 5 req/min budget");
            permit.Lease?.Dispose();
        }

        var sixth = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
        sixth.Acquired.Should().BeFalse("6th request exceeds 5 req/min budget");

        // Independent account_id keeps its own budget
        var otherAccount = await coordinator.TryAcquireAccountReadAsync("acc_2", CancellationToken.None);
        otherAccount.Acquired.Should().BeTrue();
        otherAccount.Lease?.Dispose();
    }

    [Fact]
    public async Task Clamps_read_budget_to_maximum_six_requests_per_minute()
    {
        var clock = new MutableClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
        var options = new ShamCashOptions { ReadBudgetPerMinute = 50, ReadWindowSeconds = 60 };
        using var coordinator = new ShamCashRateLimitCoordinator(options, clock);

        for (var i = 0; i < 6; i++)
        {
            var permit = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
            permit.Acquired.Should().BeTrue();
            permit.Lease?.Dispose();
        }

        var seventh = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
        seventh.Acquired.Should().BeFalse();
    }

    [Fact]
    public async Task Shared_retry_after_cooldown_blocks_both_account_reads_and_invoice_reads_until_expiry()
    {
        var clock = new MutableClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
        var options = new ShamCashOptions { ReadBudgetPerMinute = 6, ReadWindowSeconds = 60 };
        using var coordinator = new ShamCashRateLimitCoordinator(options, clock);

        coordinator.RecordRetryAfter("acc_1", TimeSpan.FromSeconds(15));

        var accountRead = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
        accountRead.Acquired.Should().BeFalse();
        accountRead.RetryAfter.Should().Be(TimeSpan.FromSeconds(15));

        var invoiceRead = coordinator.TryCheckInvoiceRead("acc_1");
        invoiceRead.Allowed.Should().BeFalse();
        invoiceRead.RetryAfter.Should().Be(TimeSpan.FromSeconds(15));

        // Unrelated account is unaffected
        (await coordinator.TryAcquireAccountReadAsync("acc_2", CancellationToken.None)).Acquired.Should().BeTrue();
        coordinator.TryCheckInvoiceRead("acc_2").Allowed.Should().BeTrue();

        // Advance clock past cooldown
        clock.Now = clock.Now.AddSeconds(16);

        var afterCooldownAccount = await coordinator.TryAcquireAccountReadAsync("acc_1", CancellationToken.None);
        afterCooldownAccount.Acquired.Should().BeTrue();
        afterCooldownAccount.Lease?.Dispose();
        coordinator.TryCheckInvoiceRead("acc_1").Allowed.Should().BeTrue();
    }

    [Fact]
    public void Invoice_reads_do_not_consume_account_read_sliding_window_budget()
    {
        var clock = new MutableClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
        using var coordinator = new ShamCashRateLimitCoordinator(new ShamCashOptions(), clock);

        for (var i = 0; i < 20; i++)
            coordinator.TryCheckInvoiceRead("acc_1").Allowed.Should().BeTrue();
    }

    private sealed class MutableClock(DateTime now) : IClock
    {
        public DateTime Now { get; set; } = now;
    }
}
