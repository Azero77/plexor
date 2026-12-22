using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Payments.UnitTests.Application;

public sealed class FinanceReviewApplicationTests
{
    [Fact]
    public async Task Open_apply_unapplied_funds_rejects_active_enrollment_and_excess_over_remaining_balance()
    {
        var fixture = new ReviewFixture(movementAmount: 50m, remainingUnapplied: 50m, approvedUnresolved: 30m);
        await using var sp = fixture.BuildServiceProvider(hasActiveEnrollment: false);
        var sender = sp.GetRequiredService<ISender>();

        // 25 > 50 - 30 = 20 available
        var overAllocated = await sender.Send(new OpenPaymentReview(
            fixture.TenantId,
            nameof(PaymentReviewCaseType.ApplyUnappliedFunds),
            fixture.ProviderAccountId,
            fixture.IncomingTx.Id,
            fixture.Session.Id,
            null, null, null, null, null,
            25m,
            "USD",
            null, null,
            fixture.MakerId,
            "sup-1",
            "ev-1"));

        overAllocated.IsError.Should().BeTrue();
        overAllocated.FirstError.Code.Should().Be("PaymentReview.InsufficientUnappliedBalance");

        // Enrolled student is rejected before opening case
        var enrolledFixture = new ReviewFixture(movementAmount: 50m, remainingUnapplied: 50m, approvedUnresolved: 0m);
        await using var enrolledSp = enrolledFixture.BuildServiceProvider(hasActiveEnrollment: true);
        var enrolledSender = enrolledSp.GetRequiredService<ISender>();

        var enrolled = await enrolledSender.Send(new OpenPaymentReview(
            enrolledFixture.TenantId,
            nameof(PaymentReviewCaseType.ApplyUnappliedFunds),
            enrolledFixture.ProviderAccountId,
            enrolledFixture.IncomingTx.Id,
            enrolledFixture.Session.Id,
            null, null, null, null, null,
            50m,
            "USD",
            null, null,
            enrolledFixture.MakerId,
            "sup-2",
            "ev-2"));

        enrolled.IsError.Should().BeTrue();
        enrolled.FirstError.Code.Should().Be("PaymentReview.ActiveEnrollmentExists");
    }

    [Fact]
    public async Task Decide_payment_review_rejects_same_actor_and_over_allocation_against_derived_balance()
    {
        var fixture = new ReviewFixture(movementAmount: 100m, remainingUnapplied: 100m, approvedUnresolved: 80m);
        var reviewCase = PaymentReviewCase.OpenUnappliedReturn(
            Guid.NewGuid(), fixture.TenantId, fixture.ProviderAccountId, fixture.IncomingTx.Id,
            Money.Create(25m, "USD").Value, fixture.MakerId, "sup-3", "ev-3", fixture.Clock.Now).Value;
        fixture.Store.Cases[reviewCase.Id] = reviewCase;

        await using var sp = fixture.BuildServiceProvider(hasActiveEnrollment: false);
        var sender = sp.GetRequiredService<ISender>();

        var sameActor = await sender.Send(new DecidePaymentReview(reviewCase.Id, true, fixture.MakerId));
        sameActor.IsError.Should().BeTrue();
        sameActor.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var overAllocated = await sender.Send(new DecidePaymentReview(reviewCase.Id, true, fixture.CheckerId));
        overAllocated.IsError.Should().BeTrue();
        overAllocated.FirstError.Code.Should().Be("PaymentReview.InsufficientUnappliedBalance");
    }

    [Fact]
    public async Task Return_unapplied_funds_rejects_reusing_outgoing_movement_already_linked_to_another_case()
    {
        var fixture = new ReviewFixture(movementAmount: 100m, remainingUnapplied: 100m, approvedUnresolved: 0m);
        var reviewCase = PaymentReviewCase.OpenUnappliedReturn(
            Guid.NewGuid(), fixture.TenantId, fixture.ProviderAccountId, fixture.IncomingTx.Id,
            Money.Create(40m, "USD").Value, fixture.MakerId, "sup-4", "ev-4", fixture.Clock.Now).Value;
        reviewCase.Approve(fixture.CheckerId, fixture.Clock.Now).IsError.Should().BeFalse();
        fixture.Store.Cases[reviewCase.Id] = reviewCase;

        var existingOutgoing = ProviderTransaction.Record(
            Guid.NewGuid(), fixture.ProviderAccountId, null, "out-already-used", null, null,
            ProviderTransactionType.Transfer, ProviderTransactionDirection.Outgoing,
            Money.Create(40m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value,
            fixture.Clock.Now, fixture.Clock.Now).Value;
        fixture.Store.Movements[(fixture.ProviderAccountId, "out-already-used")] = existingOutgoing;
        fixture.Store.LinkedOutgoingIds.Add(existingOutgoing.Id);

        await using var sp = fixture.BuildServiceProvider(hasActiveEnrollment: false);
        var sender = sp.GetRequiredService<ISender>();

        var result = await sender.Send(new ReturnUnappliedFunds(
            reviewCase.Id,
            "out-already-used",
            fixture.Clock.Now,
            "ev-out-1",
            fixture.CheckerId));

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("UnappliedReturn.OutgoingMovementAlreadyLinked");
    }

    [Fact]
    public async Task Open_unapplied_return_rejects_tenant_scoped_caller_on_wholly_unmatched_movement()
    {
        var fixture = new ReviewFixture(movementAmount: 100m, remainingUnapplied: 100m, approvedUnresolved: 0m);
        var unmatchedNoExtPayment = ProviderTransaction.Record(
            Guid.NewGuid(), fixture.ProviderAccountId, null, "in-unmatched-1", null, null,
            ProviderTransactionType.Transfer, ProviderTransactionDirection.Incoming,
            Money.Create(100m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value,
            fixture.Clock.Now, fixture.Clock.Now).Value;
        fixture.Store.Movements[(unmatchedNoExtPayment.ProviderAccountId, unmatchedNoExtPayment.ExternalTransactionId)] = unmatchedNoExtPayment;

        var unmatchedNoSession = ProviderTransaction.Record(
            Guid.NewGuid(), fixture.ProviderAccountId, null, "in-unmatched-2", "inv-unknown", null,
            ProviderTransactionType.Transfer, ProviderTransactionDirection.Incoming,
            Money.Create(100m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value,
            fixture.Clock.Now, fixture.Clock.Now).Value;
        fixture.Store.Movements[(unmatchedNoSession.ProviderAccountId, unmatchedNoSession.ExternalTransactionId)] = unmatchedNoSession;
        fixture.Store.SessionTenantsByExternalCheckout[(fixture.ProviderAccountId, "inv-unknown")] = null;

        await using var sp = fixture.BuildServiceProvider(hasActiveEnrollment: false);
        var sender = sp.GetRequiredService<ISender>();

        var tenantNullExt = await sender.Send(new OpenPaymentReview(
            fixture.TenantId,
            nameof(PaymentReviewCaseType.UnappliedReturn),
            fixture.ProviderAccountId,
            unmatchedNoExtPayment.Id,
            null, null, null, null, null, null,
            50m,
            "USD",
            null, null,
            fixture.MakerId,
            null,
            "ev-tenant-unmatched-1"));

        tenantNullExt.IsError.Should().BeTrue();
        tenantNullExt.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var tenantNoLinkedSession = await sender.Send(new OpenPaymentReview(
            fixture.TenantId,
            nameof(PaymentReviewCaseType.UnappliedReturn),
            fixture.ProviderAccountId,
            unmatchedNoSession.Id,
            null, null, null, null, null, null,
            50m,
            "USD",
            null, null,
            fixture.MakerId,
            null,
            "ev-tenant-unmatched-2"));

        tenantNoLinkedSession.IsError.Should().BeTrue();
        tenantNoLinkedSession.FirstError.Type.Should().Be(ErrorType.Forbidden);

        // Platform-scoped caller (TenantId == null) is allowed on wholly unmatched movements
        var platformResult = await sender.Send(new OpenPaymentReview(
            null,
            nameof(PaymentReviewCaseType.UnappliedReturn),
            fixture.ProviderAccountId,
            unmatchedNoExtPayment.Id,
            null, null, null, null, null, null,
            50m,
            "USD",
            null, null,
            fixture.MakerId,
            null,
            "ev-platform-unmatched"));

        platformResult.IsError.Should().BeFalse();
    }

    [Fact]
    public void Open_payment_review_is_a_single_transactional_command()
    {
        typeof(OpenPaymentReview).Should().Implement<AlphaZero.Shared.Application.ITransactionalCommand>();
    }

    private sealed class ReviewFixture
    {
        public ReviewFixture(decimal movementAmount, decimal remainingUnapplied, decimal approvedUnresolved)
        {
            var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            Clock = new FixedClock(now);
            TenantId = Guid.NewGuid();
            MakerId = Guid.NewGuid();
            CheckerId = Guid.NewGuid();
            ProviderAccountId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var priceId = Guid.NewGuid();
            var routeId = Guid.NewGuid();
            var userId = Guid.NewGuid();

            var product = Product.Create(productId, TenantId, "CoursePlan", Guid.NewGuid(), Guid.NewGuid(),
                "az:courseplan:t/c/p", "Plan", SourceAvailability.Available, 1, now).Value;
            var price = Price.Create(priceId, TenantId, productId, Money.Create(50m, "USD").Value, MakerId, now).Value;
            Session = CheckoutSession.Create(Guid.NewGuid(), TenantId, userId, productId, priceId, routeId, now).Value;
            Session.Expire(now.AddMinutes(30));

            IncomingTx = ProviderTransaction.Record(
                Guid.NewGuid(), ProviderAccountId, null, "in-tx-1", "inv-1", null,
                ProviderTransactionType.Capture, ProviderTransactionDirection.Incoming,
                Money.Create(movementAmount, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value,
                now, now).Value;

            Store = new InMemoryFinanceReviewStore(
                product,
                price,
                new RouteAccountSnapshot(routeId, ProviderAccountId, "USD", "USD", PresentmentMode.Exact, true),
                Session,
                IncomingTx,
                remainingUnapplied,
                approvedUnresolved);
        }

        public FixedClock Clock { get; }
        public Guid TenantId { get; }
        public Guid MakerId { get; }
        public Guid CheckerId { get; }
        public Guid ProviderAccountId { get; }
        public CheckoutSession Session { get; }
        public ProviderTransaction IncomingTx { get; }
        public InMemoryFinanceReviewStore Store { get; }

        public ServiceProvider BuildServiceProvider(bool hasActiveEnrollment)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IClock>(Clock);
            services.AddSingleton<IFinanceReviewStore>(Store);
            services.AddSingleton<IAftercareStore>(new StubAftercareStore());
            services.AddSingleton<ISettlementStore>(new StubSettlementStore());
            services.AddSingleton(new SettlementOptions());
            services.AddSingleton<IPayableEligibilityChecker>(new StubPayableEligibilityChecker(hasActiveEnrollment));
            services.AddSingleton<ILedgerWriter>(new StubLedgerWriter());
            services.AddSingleton<IPublishEndpoint>(new StubPublishEndpoint());
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(OpenPaymentReview).Assembly));
            return services.BuildServiceProvider();
        }
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class StubSettlementStore : ISettlementStore
    {
        public Task<SettlementLedgerAccountSnapshot?> GetLedgerAccountAsync(Guid accountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<SettlementLedgerAccountSnapshot?> LockPayableAccountAsync(Guid payableAccountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<SettlementProviderAccountSnapshot?> GetProviderAccountAsync(Guid providerAccountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> HasInFlightSettlementCaseAsync(Guid payableAccountId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<SettlementPolicyDataSnapshot?> GetSettlementPolicyDataAsync(Guid tenantId, Guid providerAccountId, Guid payableAccountId, string currency, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ProviderTransaction?> LockOutgoingMovementAsync(Guid movementId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> IsMovementLinkedToSettlementAsync(Guid movementId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AlphaZero.Modules.Payments.Domain.Settlements.Settlement?> GetSettlementByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task AddSettlementAsync(AlphaZero.Modules.Payments.Domain.Settlements.Settlement settlement, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Guid> AddStaleSettlementFindingAsync(Guid providerAccountId, Guid settlementId, Guid reviewCaseId, Guid payableAccountId, decimal settledAmount, decimal settleableBalance, string currency, string reason, DateTime now, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubPayableEligibilityChecker(bool hasActiveEntitlement) : IPayableEligibilityChecker
    {
        public Task<ErrorOr<bool>> HasActiveEntitlementAsync(Guid tenantId, Guid userId, string itemType,
            string targetResourceArn, CancellationToken cancellationToken) =>
            Task.FromResult<ErrorOr<bool>>(hasActiveEntitlement);
    }

    private sealed class StubLedgerWriter : ILedgerWriter
    {
        public Task<Guid> PostAsync(LedgerPosting posting, CancellationToken cancellationToken) =>
            Task.FromResult(posting.Id);
    }

    private sealed class StubAftercareStore : IAftercareStore
    {
        public Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult<PurchaseProviderSnapshot?>(null);
        public Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult<Purchase?>(null);
        public Task UpdatePurchaseAsync(Purchase purchase, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(Guid purchaseId, Guid? excludeRefundId, CancellationToken cancellationToken) => Task.FromResult(new RefundabilitySnapshot(0m, 0m, 0m));
        public Task<int?> GetAcademyRefundWindowDaysAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult<int?>(null);
        public Task<bool> HasOpenDisputeAsync(Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult(false);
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
        public Task<Refund?> LockRefundAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> FindRefundByIdAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> FindRefundByExternalIdAsync(Guid providerAccountId, string externalRefundId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task AddRefundAsync(Refund refund, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ProviderAccountRefundSnapshot?> GetProviderAccountForRefundAsync(Guid providerAccountId, CancellationToken cancellationToken) => Task.FromResult<ProviderAccountRefundSnapshot?>(null);
        public Task<string?> GetPurchaseProductArnAsync(Guid productId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task LockAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReversalAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());
        public Task<Guid?> FindLedgerEntryIdByRefundAsync(Guid refundId, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
        public Task<Dispute?> FindDisputeByExternalIdAsync(Guid providerAccountId, string externalDisputeId, CancellationToken cancellationToken) => Task.FromResult<Dispute?>(null);
        public Task<Dispute?> LockDisputeAsync(Guid disputeId, CancellationToken cancellationToken) => Task.FromResult<Dispute?>(null);
        public Task AddDisputeAsync(Dispute dispute, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateDisputeAsync(Dispute dispute, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Guid?> FindLedgerEntryIdByDisputeAndTypeAsync(Guid disputeId, LedgerEntryType entryType, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task AddReconciliationFindingAsync(Guid? providerAccountId, string runKind, string severity, string findingKind, Guid? aggregateId, string detail, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubPublishEndpoint : IPublishEndpoint
    {
        public ConnectHandle ConnectPublishObserver(IPublishObserver observer) => throw new NotImplementedException();
        public Task Publish<T>(T message, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(T message, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(T message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish(object message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, Type messageType, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish(object message, Type messageType, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<T>(object values, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(object values, IPipe<PublishContext<T>> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
        public Task Publish<T>(object values, IPipe<PublishContext> publishPipe, CancellationToken cancellationToken = default) where T : class => Task.CompletedTask;
    }

    private sealed class InMemoryFinanceReviewStore(
        Product product,
        Price price,
        RouteAccountSnapshot route,
        CheckoutSession session,
        ProviderTransaction incomingTx,
        decimal remainingUnapplied,
        decimal approvedUnresolved) : IFinanceReviewStore
    {
        public Dictionary<Guid, PaymentReviewCase> Cases { get; } = [];
        public Dictionary<(Guid ProviderAccountId, string ExternalTransactionId), ProviderTransaction> Movements { get; } =
            new() { [(incomingTx.ProviderAccountId, incomingTx.ExternalTransactionId)] = incomingTx };
        public Dictionary<(Guid ProviderAccountId, string ExternalCheckoutId), Guid?> SessionTenantsByExternalCheckout { get; } = [];
        public HashSet<Guid> LinkedOutgoingIds { get; } = [];

        public Task<ProviderTransaction?> GetMovementByIdAsync(Guid movementId, CancellationToken cancellationToken) =>
            Task.FromResult(Movements.Values.SingleOrDefault(m => m.Id == movementId));

        public Task<ProviderTransaction?> LockIncomingMovementAsync(Guid movementId, CancellationToken cancellationToken) =>
            GetMovementByIdAsync(movementId, cancellationToken);

        public Task<ProviderTransaction?> FindMovementByExternalIdAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) =>
            Task.FromResult(Movements.GetValueOrDefault((providerAccountId, externalTransactionId)));

        public Task LockMovementIdentityAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken)
        {
            Movements[(movement.ProviderAccountId, movement.ExternalTransactionId)] = movement;
            return Task.CompletedTask;
        }

        public Task<bool> IsOutgoingMovementLinkedAsync(Guid movementId, CancellationToken cancellationToken) =>
            Task.FromResult(LinkedOutgoingIds.Contains(movementId));

        public Task<PaymentReviewCase?> GetReviewCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(Cases.GetValueOrDefault(caseId));

        public Task<PaymentReviewCase?> LockReviewCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            GetReviewCaseAsync(caseId, cancellationToken);

        public Task<bool> HasOpenCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
            Task.FromResult(Cases.Values.Any(c => c.ProviderTransactionId == incomingMovementId && c.Status == PaymentReviewCaseStatus.Open));

        public Task<bool> HasApprovedOrResolvedApplyCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
            Task.FromResult(Cases.Values.Any(c =>
                c.ProviderTransactionId == incomingMovementId
                && c.Type == PaymentReviewCaseType.ApplyUnappliedFunds
                && c.Status is PaymentReviewCaseStatus.Approved or PaymentReviewCaseStatus.Resolved));

        public Task AddReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken)
        {
            Cases[reviewCase.Id] = reviewCase;
            return Task.CompletedTask;
        }

        public Task UpdateReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken)
        {
            Cases[reviewCase.Id] = reviewCase;
            return Task.CompletedTask;
        }

        public Task<UnappliedBalanceSnapshot> GetUnappliedBalanceSnapshotAsync(Guid incomingMovementId, Guid? excludeCaseId, CancellationToken cancellationToken) =>
            Task.FromResult(new UnappliedBalanceSnapshot(remainingUnapplied, approvedUnresolved));

        public Task<bool> HasUnappliedReceiptLedgerEntryAsync(Guid incomingMovementId, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(sessionId == session.Id ? session : null);

        public Task<CheckoutSession?> LockCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
            GetCheckoutSessionAsync(sessionId, cancellationToken);

        public Task<CheckoutSession?> LockPendingSessionForUserProductAsync(Guid userId, Guid productId, CancellationToken cancellationToken) =>
            Task.FromResult<CheckoutSession?>(null);

        public Task<Guid?> FindSessionTenantByExternalCheckoutAsync(Guid providerAccountId, string externalCheckoutId, CancellationToken cancellationToken) =>
            Task.FromResult(SessionTenantsByExternalCheckout.TryGetValue((providerAccountId, externalCheckoutId), out var tenant)
                ? tenant
                : session.TenantId);

        public Task AddCheckoutSessionAsync(CheckoutSession newSession, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateCheckoutSessionAsync(CheckoutSession updated, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<RouteAccountSnapshot?> GetRouteSnapshotAsync(Guid routeId, CancellationToken cancellationToken) =>
            Task.FromResult(routeId == route.RouteId ? route : null);

        public Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken) =>
            Task.FromResult(priceId == price.Id ? price : null);

        public Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken) =>
            Task.FromResult(productId == product.Id ? product : null);

        public Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<AcademyPaymentSettingsSnapshot?>(new AcademyPaymentSettingsSnapshot(0.25m));

        public Task<Purchase?> GetPurchaseByIdAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult<Purchase?>(null);

        public Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            GetPurchaseByIdAsync(purchaseId, cancellationToken);

        public Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken) =>
            Task.FromResult<Purchase?>(null);

        public Task<Guid?> FindLedgerEntryIdByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);

        public Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task EnsureAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetApplyUnappliedAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());

        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReturnUnappliedAccountsAsync(Guid providerAccountId, string currency, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<LedgerAccountRole, Guid>>(new Dictionary<LedgerAccountRole, Guid>());

        public Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> GetLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, LedgerAccountSummary>>(new Dictionary<Guid, LedgerAccountSummary>());

        public Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> LockLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            GetLedgerAccountsAsync(providerAccountId, accountIds, cancellationToken);

        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) =>
            Task.FromResult(Guid.NewGuid());

        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<UnappliedTransactionsPage> ListUnappliedTransactionsAsync(Guid? tenantId, Guid? providerAccountId, bool onlyWithRemainingBalance, int page, int pageSize, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PaymentReviewCasesPage> ListReviewCasesAsync(Guid? tenantId, PaymentReviewCaseStatus? status, PaymentReviewCaseType? type, Guid? providerAccountId, int page, int pageSize, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<PaymentReviewCaseDto?> GetReviewCaseDtoAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }
}
