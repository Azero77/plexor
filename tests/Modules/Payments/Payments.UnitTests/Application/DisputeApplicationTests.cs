using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Payments.UnitTests.Application;

public sealed class DisputeApplicationTests
{
    [Fact]
    public async Task Open_withdrawn_reinstated_won_restores_Q41_without_revocation()
    {
        var fixture = new DisputeFixture();
        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        // 1. Opened -> zero Ledger, zero Q41
        var openRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeOpened(fixture.Account.Id, fixture.Purchase.Id, "dp_won_1", "fraudulent", 100m, "USD", fixture.Clock.Now)],
            Guid.NewGuid()));
        openRes.IsError.Should().BeFalse();
        openRes.Value.AppliedCount.Should().Be(1);
        fixture.LedgerWriter.Posted.Should().BeEmpty();
        fixture.Publisher.Revocations.Should().BeEmpty();

        // 2. Withdrawn -> DisputeLoss + Q41 exposure
        var withdrawRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeFundsWithdrawn(
                fixture.Account.Id, fixture.Purchase.Id, "dp_won_1", "fraudulent",
                "txn_dw_1", "pi_1", "dp_won_1", 100m, "USD", 15m, fixture.Clock.Now, fixture.Clock.Now.AddMinutes(5))],
            Guid.NewGuid()));
        withdrawRes.IsError.Should().BeFalse();
        fixture.LedgerWriter.Posted.Should().ContainSingle(e => e.Type == LedgerEntryType.DisputeLoss);
        var snapWithdrawn = await fixture.Store.GetRefundabilitySnapshotAsync(fixture.Purchase.Id, null, CancellationToken.None);
        snapWithdrawn.WithdrawnUnreinstatedDisputeExposure.Should().Be(100m);
        snapWithdrawn.LostDisputeWithdrawnTotal.Should().Be(0m);
        fixture.Purchase.Status.Should().Be(PurchaseStatus.Paid);

        // 3. Reinstated -> DisputeWon + Q41 restored
        var reinstateRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeFundsReinstated(
                fixture.Account.Id, fixture.Purchase.Id, "dp_won_1",
                "txn_dr_1", "pi_1", "dp_won_1", 100m, "USD", 0m, fixture.Clock.Now.AddMinutes(10))],
            Guid.NewGuid()));
        reinstateRes.IsError.Should().BeFalse();
        fixture.LedgerWriter.Posted.Should().ContainSingle(e => e.Type == LedgerEntryType.DisputeWon);
        var snapReinstated = await fixture.Store.GetRefundabilitySnapshotAsync(fixture.Purchase.Id, null, CancellationToken.None);
        snapReinstated.WithdrawnUnreinstatedDisputeExposure.Should().Be(0m);

        // 4. Closed Won -> zero Ledger, zero revocation
        var countBeforeClose = fixture.LedgerWriter.Posted.Count;
        var closeRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeClosed(
                fixture.Account.Id, fixture.Purchase.Id, "dp_won_1", "fraudulent",
                DisputeStatus.Won, 100m, "USD", fixture.Clock.Now, fixture.Clock.Now.AddMinutes(20))],
            Guid.NewGuid()));
        closeRes.IsError.Should().BeFalse();
        fixture.LedgerWriter.Posted.Count.Should().Be(countBeforeClose);
        fixture.Publisher.Revocations.Should().BeEmpty();
        fixture.Purchase.Status.Should().Be(PurchaseStatus.Paid);
    }

    [Fact]
    public async Task Out_of_order_closed_before_withdrawn_and_reinstated_before_withdrawn_converge_safely()
    {
        var fixture = new DisputeFixture();
        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        // 1. Reinstated before withdrawn fails cleanly for outbox retry
        var earlyReinstate = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeFundsReinstated(
                fixture.Account.Id, fixture.Purchase.Id, "dp_ooo_1",
                "txn_dr_ooo", "pi_1", "dp_ooo_1", 40m, "USD", 0m, fixture.Clock.Now)],
            Guid.NewGuid()));
        earlyReinstate.IsError.Should().BeTrue();
        earlyReinstate.FirstError.Code.Should().Be("Dispute.WithdrawalNotYetProcessed");

        // 2. Closed(Lost) arrives BEFORE created & BEFORE funds_withdrawn -> inserts Open->Lost, publishes revocation once, Purchase stays Paid
        var closedRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeClosed(
                fixture.Account.Id, fixture.Purchase.Id, "dp_ooo_1", "fraudulent",
                DisputeStatus.Lost, 40m, "USD", fixture.Clock.Now, fixture.Clock.Now.AddMinutes(5))],
            Guid.NewGuid()));
        closedRes.IsError.Should().BeFalse();
        fixture.Publisher.Revocations.Should().ContainSingle(r => r.CauseType == "Dispute");
        fixture.Purchase.Status.Should().Be(PurchaseStatus.Paid);

        // Duplicate closed(Lost) does not re-publish revocation
        var dupClose = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeClosed(
                fixture.Account.Id, fixture.Purchase.Id, "dp_ooo_1", "fraudulent",
                DisputeStatus.Lost, 40m, "USD", fixture.Clock.Now, fixture.Clock.Now.AddMinutes(5))],
            Guid.NewGuid()));
        dupClose.IsError.Should().BeFalse();
        dupClose.Value.DuplicateCount.Should().Be(1);
        fixture.Publisher.Revocations.Should().HaveCount(1);

        // 3. Delayed funds_withdrawn arrives -> stamps fee on Lost dispute, posts DisputeLoss, transitions partial Purchase -> PartiallyRefunded
        var withdrawRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeFundsWithdrawn(
                fixture.Account.Id, fixture.Purchase.Id, "dp_ooo_1", "fraudulent",
                "txn_dw_ooo", "pi_1", "dp_ooo_1", 40m, "USD", 15m, fixture.Clock.Now, fixture.Clock.Now.AddMinutes(10))],
            Guid.NewGuid()));
        withdrawRes.IsError.Should().BeFalse();
        fixture.LedgerWriter.Posted.Should().ContainSingle(e => e.Type == LedgerEntryType.DisputeLoss);
        fixture.Store.Disputes.Values.Single().ProviderDisputeFee.Amount.Should().Be(15m);
        fixture.Purchase.Status.Should().Be(PurchaseStatus.PartiallyRefunded);
    }

    [Fact]
    public async Task Dispute_withdrawal_on_already_refunded_purchase_allows_negative_payable_and_emits_critical_finding()
    {
        var fixture = new DisputeFixture();
        // Pre-seed a succeeded full refund of $100
        var existingRefund = Refund.CreateFromProviderNotice(
            Guid.NewGuid(), fixture.Purchase.Id, fixture.TenantId, fixture.Account.Id,
            "re_existing", Money.Create(100m, "USD").Value, RefundReasonCode.RequestedByCustomer,
            true, "Already refunded", fixture.Clock.Now).Value;
        existingRefund.Succeed(Guid.NewGuid(), fixture.Clock.Now, "re_existing");
        fixture.Store.Refunds[existingRefund.Id] = existingRefund;
        fixture.Purchase.RecordConfirmedRefund(Money.Create(100m, "USD").Value, 100m, fixture.Clock.Now);

        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        var withdrawRes = await sender.Send(new ApplyNormalizedProviderActions(
            [new NormalizedWebhookAction.DisputeFundsWithdrawn(
                fixture.Account.Id, fixture.Purchase.Id, "dp_over_1", "fraudulent",
                "txn_dw_over", "pi_1", "dp_over_1", 100m, "USD", 15m, fixture.Clock.Now, fixture.Clock.Now.AddMinutes(5))],
            Guid.NewGuid()));
        withdrawRes.IsError.Should().BeFalse();
        fixture.LedgerWriter.Posted.Should().ContainSingle(e => e.Type == LedgerEntryType.DisputeLoss);
        fixture.Repo.Findings.Should().ContainSingle(f => f.Severity == "Critical" && f.Kind == "DisputeOverCapacity");
    }

    private sealed class DisputeFixture
    {
        public DisputeFixture()
        {
            var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
            Clock = new FixedClock(now);
            TenantId = Guid.NewGuid();
            StudentId = Guid.NewGuid();
            Account = ProviderConfiguration.ConfigureAccount(
                Guid.NewGuid(), ProviderName.Create("stripe").Value, ProviderEnvironment.Test,
                "acct_test", ProviderAccountStatus.Active, "stripe/test/api-key", "stripe/test/webhook-secret", now).Value;

            var movement = ProviderTransaction.Record(
                Guid.NewGuid(), Account.Id, null, "txn_cap_1", "pi_1", "cs_1",
                ProviderTransactionType.Capture, ProviderTransactionDirection.Incoming,
                Money.Create(100m, "USD").Value, Money.Create(3.20m, "USD").Value, now, now).Value;

            Purchase = Purchase.CreateFromCapture(
                Guid.NewGuid(), TenantId, StudentId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Account.Id, movement, "Course Plan", Money.Create(100m, "USD").Value,
                Money.Create(100m, "USD").Value, null, 0.25m, "pi_1", now).Value;

            LedgerWriter = new RecordingLedgerWriter();
            Store = new InMemoryDisputeAftercareStore(Purchase, LedgerWriter);
            Repo = new InMemoryCaptureRepo();
            Publisher = new RecordingPublishEndpoint();
        }

        public FixedClock Clock { get; }
        public Guid TenantId { get; }
        public Guid StudentId { get; }
        public ProviderConfiguration Account { get; }
        public Purchase Purchase { get; }
        public RecordingLedgerWriter LedgerWriter { get; }
        public InMemoryDisputeAftercareStore Store { get; }
        public InMemoryCaptureRepo Repo { get; }
        public RecordingPublishEndpoint Publisher { get; }

        public ServiceProvider BuildServiceProvider()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IClock>(Clock);
            services.AddSingleton<IAftercareStore>(Store);
            services.AddSingleton<IPurchaseCaptureRepository>(Repo);
            services.AddSingleton<ILedgerWriter>(LedgerWriter);
            services.AddSingleton<IPublishEndpoint>(Publisher);
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(ApplyNormalizedProviderActions).Assembly));
            return services.BuildServiceProvider();
        }
    }

    private sealed class FixedClock(DateTime now) : IClock { public DateTime Now => now; }

    private sealed class RecordingLedgerWriter : ILedgerWriter
    {
        public List<LedgerPosting> Posted { get; } = [];
        public Task<Guid> PostAsync(LedgerPosting posting, CancellationToken cancellationToken)
        {
            Posted.Add(posting);
            return Task.FromResult(posting.Id);
        }
    }

    private sealed class RecordingPublishEndpoint : IPublishEndpoint
    {
        public List<PurchaseAccessRevocationRequestedIntegrationEvent> Revocations { get; } = [];
        public ConnectHandle ConnectPublishObserver(IPublishObserver observer) => throw new NotImplementedException();
        public Task Publish<T>(T message, CancellationToken cancellationToken = default) where T : class
        {
            if (message is PurchaseAccessRevocationRequestedIntegrationEvent rev) Revocations.Add(rev);
            return Task.CompletedTask;
        }
        public Task Publish<T>(T message, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class => Publish(message, cancellationToken);
        public Task Publish<T>(T message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class => Publish(message, cancellationToken);
        public Task Publish(object message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, Type messageType, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, Type messageType, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<T>(object values, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(object values, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(object values, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
    }

    private sealed class InMemoryDisputeAftercareStore(Purchase purchase, RecordingLedgerWriter ledger) : IAftercareStore
    {
        public Dictionary<Guid, Refund> Refunds { get; } = [];
        public Dictionary<Guid, Dispute> Disputes { get; } = [];

        public Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult<PurchaseProviderSnapshot?>(null);
        public Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult<Purchase?>(purchaseId == purchase.Id ? purchase : null);
        public Task UpdatePurchaseAsync(Purchase updated, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(Guid purchaseId, Guid? excludeRefundId, CancellationToken cancellationToken)
        {
            var pendingAndSucceeded = Refunds.Values
                .Where(r => r.PurchaseId == purchaseId && r.Status is RefundStatus.Pending or RefundStatus.Succeeded)
                .Sum(r => r.Amount.Amount);
            var succeededExcluding = Refunds.Values
                .Where(r => r.PurchaseId == purchaseId && r.Status == RefundStatus.Succeeded && r.Id != excludeRefundId)
                .Sum(r => r.Amount.Amount);
            var exposure = Disputes.Values
                .Where(d => d.PurchaseId == purchaseId
                    && d.Status is DisputeStatus.Open or DisputeStatus.Lost
                    && ledger.Posted.Any(le => le.DisputeId == d.Id && le.Type == LedgerEntryType.DisputeLoss)
                    && !ledger.Posted.Any(le => le.DisputeId == d.Id && le.Type == LedgerEntryType.DisputeWon))
                .Sum(d => d.Amount.Amount);
            var lostTotal = Disputes.Values
                .Where(d => d.PurchaseId == purchaseId
                    && d.Status == DisputeStatus.Lost
                    && ledger.Posted.Any(le => le.DisputeId == d.Id && le.Type == LedgerEntryType.DisputeLoss)
                    && !ledger.Posted.Any(le => le.DisputeId == d.Id && le.Type == LedgerEntryType.DisputeWon))
                .Sum(d => d.Amount.Amount);
            return Task.FromResult(new RefundabilitySnapshot(pendingAndSucceeded, exposure, succeededExcluding, lostTotal));
        }

        public Task<int?> GetAcademyRefundWindowDaysAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult<int?>(null);
        public Task<bool> HasOpenDisputeAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult(Disputes.Values.Any(d => d.PurchaseId == purchaseId && d.Status == DisputeStatus.Open));
        public Task<bool> HasOpenRefundRequestAsync(Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> HasPendingRefundAsync(Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<RefundRequest?> LockRefundRequestAsync(Guid refundRequestId, CancellationToken cancellationToken) => Task.FromResult<RefundRequest?>(null);
        public Task AddRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<RefundRequestItem>> ListStudentPurchaseRefundRequestsAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);
        public Task<IReadOnlyList<RefundRequestItem>> ListStudentRefundRequestsAsync(Guid tenantId, Guid userId, string? status, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);
        public Task<IReadOnlyList<RefundRequestItem>> ListPlatformRefundRequestsAsync(Guid? tenantId, Guid? purchaseId, string? status, int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);
        public Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> LockRefundAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult(Refunds.GetValueOrDefault(refundId));
        public Task<Refund?> FindRefundByIdAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult(Refunds.GetValueOrDefault(refundId));
        public Task<Refund?> FindRefundByExternalIdAsync(Guid providerAccountId, string externalRefundId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task AddRefundAsync(Refund refund, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ProviderAccountRefundSnapshot?> GetProviderAccountForRefundAsync(Guid providerAccountId, CancellationToken cancellationToken) => Task.FromResult<ProviderAccountRefundSnapshot?>(null);
        public Task<string?> GetPurchaseProductArnAsync(Guid productId, CancellationToken cancellationToken) => Task.FromResult<string?>("az:course:t:c/1/plan/1");
        public Task LockAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReversalAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>
            {
                [LedgerAccountRole.ProviderAsset] = Guid.NewGuid(),
                [LedgerAccountRole.AcademyPayable] = Guid.NewGuid(),
                [LedgerAccountRole.PlatformRevenue] = Guid.NewGuid(),
                [LedgerAccountRole.ProviderFees] = Guid.NewGuid()
            });
        public Task<Guid?> FindLedgerEntryIdByRefundAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);

        public Task<Dispute?> FindDisputeByExternalIdAsync(Guid providerAccountId, string externalDisputeId, CancellationToken cancellationToken) =>
            Task.FromResult(Disputes.Values.FirstOrDefault(d => d.ProviderAccountId == providerAccountId && d.ExternalDisputeId == externalDisputeId) is { } d
                ? Clone(d) : null);
        public Task<Dispute?> LockDisputeAsync(Guid disputeId, CancellationToken cancellationToken) =>
            Task.FromResult(Disputes.TryGetValue(disputeId, out var d) ? Clone(d) : null);
        public Task AddDisputeAsync(Dispute dispute, CancellationToken cancellationToken)
        {
            Disputes[dispute.Id] = Clone(dispute);
            return Task.CompletedTask;
        }
        public Task UpdateDisputeAsync(Dispute dispute, CancellationToken cancellationToken)
        {
            Disputes[dispute.Id] = Clone(dispute);
            return Task.CompletedTask;
        }
        public Task<Guid?> FindLedgerEntryIdByDisputeAndTypeAsync(Guid disputeId, LedgerEntryType entryType, CancellationToken cancellationToken) =>
            Task.FromResult(ledger.Posted.FirstOrDefault(e => e.DisputeId == disputeId && e.Type == entryType)?.Id);

        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task AddReconciliationFindingAsync(Guid? providerAccountId, string runKind, string severity, string findingKind, Guid? aggregateId, string detail, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private static Dispute Clone(Dispute d) => Dispute.Reconstitute(
            d.Id, d.PurchaseId, d.TenantId, d.ProviderAccountId, d.ExternalDisputeId,
            d.Status, d.Reason, d.Amount, d.ProviderDisputeFee, d.OpenedAt, d.ResolvedAt, d.ResolvedByUserId, d.OutcomeNotes);
    }

    private sealed class InMemoryCaptureRepo : IPurchaseCaptureRepository
    {
        public Dictionary<(Guid, string), ProviderTransaction> Movements { get; } = [];
        public List<(string Severity, string Kind, string Detail)> Findings { get; } = [];

        public Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken) => Task.FromResult<CheckoutSession?>(null);
        public Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken) => Task.FromResult<Price?>(null);
        public Task<Guid?> GetProviderAccountForRouteAsync(Guid routeId, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
        public Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken) => Task.FromResult<Product?>(null);
        public Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult<AcademyPaymentSettingsSnapshot?>(null);
        public Task<ProviderTransaction?> FindMovementAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) =>
            Task.FromResult(Movements.GetValueOrDefault((providerAccountId, externalTransactionId)));
        public Task LockMovementIdentityAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken)
        {
            Movements[(movement.ProviderAccountId, movement.ExternalTransactionId)] = movement;
            return Task.CompletedTask;
        }
        public Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken) => Task.FromResult<Purchase?>(null);
        public Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task EnsureAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task EnsureBankLedgerAccountAsync(string currency, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetCaptureAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetUnappliedAccountsAsync(Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetPayoutAccountsAsync(Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());
        public Task<Guid?> FindLedgerEntryIdByTransactionAndTypeAsync(Guid providerTransactionId, LedgerEntryType type, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);
        public Task<Guid> AddAuditAsync(Guid tenantId, Guid purchaseId, Guid ledgerEntryId, string action, DateTime occurredAt, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task AddReconciliationFindingAsync(Guid? providerAccountId, string runKind, string severity, string findingKind, Guid? aggregateId, string detail, DateTime now, CancellationToken cancellationToken)
        {
            Findings.Add((severity, findingKind, detail));
            return Task.CompletedTask;
        }
        public Task<bool> IsMovementLinkedToApprovedCaseOrSettlementAsync(Guid movementId, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
