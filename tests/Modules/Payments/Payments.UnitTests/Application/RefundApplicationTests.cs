using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Payments.UnitTests.Application;

public sealed class RefundApplicationTests
{
    [Fact]
    public async Task RequestRefund_distinguishes_self_service_disabled_expired_window_and_blocking_states()
    {
        var fixture = new RefundFixture(refundWindowDays: null);
        await using var spDisabled = fixture.BuildServiceProvider();
        var senderDisabled = spDisabled.GetRequiredService<ISender>();

        var disabledRes = await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Please refund"));
        disabledRes.IsError.Should().BeTrue();
        disabledRes.FirstError.Type.Should().Be(ErrorType.Conflict);
        disabledRes.FirstError.Code.Should().Be("RefundRequest.SelfServiceDisabled");

        // Zero days also maps to SelfServiceDisabled
        fixture.Store.RefundWindowDays = 0;
        var zeroRes = await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Please refund"));
        zeroRes.FirstError.Code.Should().Be("RefundRequest.SelfServiceDisabled");

        // Expired window
        fixture.Store.RefundWindowDays = 7;
        fixture.Clock.Advance(TimeSpan.FromDays(8));
        var expiredRes = await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Too late"));
        expiredRes.FirstError.Type.Should().Be(ErrorType.Conflict);
        expiredRes.FirstError.Code.Should().Be("RefundRequest.WindowExpired");

        // Reset clock inside window, test open dispute / pending refund / no remaining capacity
        fixture.Clock.Set(fixture.Purchase.PaidAt.AddDays(2));
        fixture.Store.HasOpenDispute = true;
        (await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Disputed")))
            .FirstError.Code.Should().Be("RefundRequest.OpenDisputeExists");
        fixture.Store.HasOpenDispute = false;

        fixture.Store.HasPendingRefund = true;
        (await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Pending")))
            .FirstError.Code.Should().Be("RefundRequest.PendingRefundExists");
        fixture.Store.HasPendingRefund = false;

        fixture.Store.Snapshot = new RefundabilitySnapshot(100m, 0m, 100m, 0m);
        (await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Empty")))
            .FirstError.Code.Should().Be("RefundRequest.NoRemainingCapacity");

        // Happy path + duplicate open request
        fixture.Store.Snapshot = new RefundabilitySnapshot(0m, 0m, 0m, 0m);
        var created = await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Valid reason"));
        created.IsError.Should().BeFalse();
        created.Value.Status.Should().Be("Requested");

        var duplicate = await senderDisabled.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Second"));
        duplicate.FirstError.Code.Should().Be("RefundRequest.AlreadyOpen");
    }

    [Fact]
    public async Task CancelRefundRequest_enforces_ownership_and_terminal_conflict()
    {
        var fixture = new RefundFixture(refundWindowDays: 14);
        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        var created = await sender.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Cancel test"));
        created.IsError.Should().BeFalse();

        var wrongUser = await sender.Send(new CancelRefundRequest(fixture.TenantId, Guid.NewGuid(), created.Value.RefundRequestId));
        wrongUser.IsError.Should().BeTrue();
        wrongUser.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var cancelled = await sender.Send(new CancelRefundRequest(fixture.TenantId, fixture.StudentId, created.Value.RefundRequestId));
        cancelled.IsError.Should().BeFalse();
        cancelled.Value.Status.Should().Be("Cancelled");

        var secondCancel = await sender.Send(new CancelRefundRequest(fixture.TenantId, fixture.StudentId, created.Value.RefundRequestId));
        secondCancel.IsError.Should().BeTrue();
        secondCancel.FirstError.Type.Should().Be(ErrorType.Conflict);
    }

    [Fact]
    public async Task DecideRefundRequest_handles_timeout_as_pending_and_definitive_rejection_as_failed()
    {
        // 1. Timeout leaves Approved + Pending cleanly without failing HTTP flow
        var timeoutFixture = new RefundFixture(refundWindowDays: 14);
        timeoutFixture.RefundProvider.NextResult = _ => Error.Conflict("Refund.ProviderAmbiguous", "Stripe timed out");
        await using var spTimeout = timeoutFixture.BuildServiceProvider();
        var senderTimeout = spTimeout.GetRequiredService<ISender>();

        var req1 = await senderTimeout.Send(new RequestRefund(timeoutFixture.TenantId, timeoutFixture.StudentId, timeoutFixture.Purchase.Id, "Timeout"));
        var selfApprove = await senderTimeout.Send(new DecideRefundRequest(req1.Value.RefundRequestId, true, timeoutFixture.StudentId));
        selfApprove.IsError.Should().BeTrue();
        selfApprove.FirstError.Type.Should().Be(ErrorType.Forbidden);

        var approvedTimeout = await senderTimeout.Send(new DecideRefundRequest(
            req1.Value.RefundRequestId, true, timeoutFixture.FinanceUserId, Amount: 40m, ReasonCode: "RequestedByCustomer", RevokeAccess: false, DecisionNotes: "OK"));
        approvedTimeout.IsError.Should().BeFalse();
        approvedTimeout.Value.RefundRequestStatus.Should().Be("Approved");
        approvedTimeout.Value.RefundStatus.Should().Be("Pending");
        approvedTimeout.Value.ExternalRefundId.Should().BeNull();
        approvedTimeout.Value.FailureCode.Should().Be("Refund.ProviderAmbiguous");

        // Retry after timeout succeeds at Stripe -> stamps ExternalRefundId while staying Pending
        timeoutFixture.RefundProvider.NextResult = _ => new ProviderRefundResult("re_retry_1");
        var retried = await senderTimeout.Send(new RetryRefund(approvedTimeout.Value.RefundId!.Value));
        retried.IsError.Should().BeFalse();
        retried.Value.Status.Should().Be("Pending");
        retried.Value.ExternalRefundId.Should().Be("re_retry_1");

        // 2. Definitive 4xx rejection marks Refund Failed cleanly
        var rejectFixture = new RefundFixture(refundWindowDays: 14);
        rejectFixture.RefundProvider.NextResult = _ => Error.Validation("Refund.ProviderRejected.charge_already_refunded", "Already refunded");
        await using var spReject = rejectFixture.BuildServiceProvider();
        var senderReject = spReject.GetRequiredService<ISender>();

        var req2 = await senderReject.Send(new RequestRefund(rejectFixture.TenantId, rejectFixture.StudentId, rejectFixture.Purchase.Id, "Reject test"));
        var decidedReject = await senderReject.Send(new DecideRefundRequest(
            req2.Value.RefundRequestId, true, rejectFixture.FinanceUserId, Amount: 100m));
        decidedReject.IsError.Should().BeFalse();
        decidedReject.Value.RefundRequestStatus.Should().Be("Approved");
        decidedReject.Value.RefundStatus.Should().Be("Failed");
        decidedReject.Value.FailureCode.Should().Be("Refund.ProviderRejected.charge_already_refunded");
    }

    [Fact]
    public async Task IssuePlatformRefund_rejects_open_request_and_IssueRefund_is_noop_when_webhook_races()
    {
        var fixture = new RefundFixture(refundWindowDays: 14);
        // Simulate webhook racing while CreateRefundAsync is in-flight
        fixture.RefundProvider.NextResult = req =>
        {
            var r = fixture.Store.Refunds[req.RefundId];
            r.Succeed(Guid.NewGuid(), fixture.Clock.Now, "re_raced_1", Money.Create(0m, "USD", allowZero: true).Value);
            return new ProviderRefundResult("re_raced_1");
        };

        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        // Open RefundRequest blocks direct platform refund
        var openReq = await sender.Send(new RequestRefund(fixture.TenantId, fixture.StudentId, fixture.Purchase.Id, "Open req"));
        openReq.IsError.Should().BeFalse();

        var blocked = await sender.Send(new IssuePlatformRefund(fixture.Purchase.Id, fixture.FinanceUserId, 50m));
        blocked.IsError.Should().BeTrue();
        blocked.FirstError.Type.Should().Be(ErrorType.Conflict);
        blocked.FirstError.Code.Should().Be("Refund.OpenRefundRequestExists");

        // Cancel open request -> direct platform refund succeeds; webhook race in StampRefundCallResult is an idempotent no-op
        (await sender.Send(new CancelRefundRequest(fixture.TenantId, fixture.StudentId, openReq.Value.RefundRequestId))).IsError.Should().BeFalse();
        var direct = await sender.Send(new IssuePlatformRefund(fixture.Purchase.Id, fixture.FinanceUserId, 50m, "Duplicate", RevokeAccess: true, "Direct"));
        direct.IsError.Should().BeFalse();
        direct.Value.Status.Should().Be("Succeeded");
        direct.Value.ExternalRefundId.Should().Be("re_raced_1");
    }

    [Fact]
    public async Task ApplyRefundNotice_handles_provider_originated_over_capacity_and_returned_fee_without_premature_open_dispute_refunded_status()
    {
        var fixture = new RefundFixture(refundWindowDays: 14);
        // Simulate an OPEN dispute with DisputeLoss (exposure = 60, LostDisputeWithdrawnTotal = 0)
        fixture.Store.Snapshot = new RefundabilitySnapshot(
            PendingAndSucceededRefunds: 0m,
            WithdrawnUnreinstatedDisputeExposure: 60m,
            SucceededRefundsExcludingCurrent: 0m,
            LostDisputeWithdrawnTotal: 0m);

        await using var sp = fixture.BuildServiceProvider();
        var sender = sp.GetRequiredService<ISender>();

        // Provider-originated partial refund of 50 USD -> 100 - (50 + 60) = -10 over capacity!
        // Open dispute does NOT count toward LostDisputeWithdrawnTotal, so confirmedReversalTotal = 50 < 100 -> Purchase is PartiallyRefunded (not Refunded)
        var action = new NormalizedWebhookAction.RefundNotice(
            fixture.Account.Id,
            fixture.Purchase.Id,
            RefundId: null,
            ExternalRefundId: "re_dash_over_1",
            ExternalTransactionId: "txn_refund_over_1",
            ExternalPaymentId: fixture.Purchase.ExternalPaymentId,
            ExternalObjectId: "re_dash_over_1",
            NormalizedRefundNoticeStatus.Succeeded,
            Amount: 50m,
            Currency: "USD",
            ProviderFeeRefunded: 1.50m,
            ReasonCode: RefundReasonCode.RequestedByCustomer,
            Reason: "Dashboard refund",
            OccurredAt: fixture.Clock.Now.AddMinutes(5));

        var result = await sender.Send(new ApplyNormalizedProviderActions([action]));
        result.IsError.Should().BeFalse();
        result.Value.AppliedCount.Should().Be(1);

        fixture.Purchase.Status.Should().Be(PurchaseStatus.PartiallyRefunded);
        fixture.Store.Refunds.Values.Should().ContainSingle(r =>
            r.Source == RefundSource.Provider
            && r.Status == RefundStatus.Succeeded
            && r.ProviderFeeRefunded.Amount == 1.50m);
        fixture.Repo.Findings.Should().ContainSingle(f =>
            f.Severity == "Critical" && f.Kind == "ProviderRefundOverCapacity");
        fixture.LedgerWriter.Posted.Should().ContainSingle(p => p.Type == LedgerEntryType.RefundReversal);
        // Partial without RevokeAccess does not publish revocation
        fixture.Publisher.Revocations.Should().BeEmpty();
    }

    private sealed class RefundFixture
    {
        public RefundFixture(short? refundWindowDays)
        {
            var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
            Clock = new MutableClock(now);
            TenantId = Guid.NewGuid();
            StudentId = Guid.NewGuid();
            FinanceUserId = Guid.NewGuid();

            Account = ProviderConfiguration.ConfigureAccount(
                Guid.NewGuid(),
                ProviderName.Create("stripe").Value,
                ProviderEnvironment.Test,
                "acct_stripe_unit",
                ProviderAccountStatus.Active,
                "stripe/test/api-key",
                "stripe/test/webhook-secret",
                now).Value;

            var movement = ProviderTransaction.Record(
                Guid.NewGuid(),
                Account.Id,
                null,
                "txn_cap_1",
                "pi_cap_1",
                "cs_cap_1",
                ProviderTransactionType.Capture,
                ProviderTransactionDirection.Incoming,
                Money.Create(100m, "USD").Value,
                Money.Create(3.20m, "USD").Value,
                now,
                now).Value;

            Purchase = Purchase.CreateFromCapture(
                Guid.NewGuid(),
                TenantId,
                StudentId,
                Guid.NewGuid(),
                Guid.NewGuid(),
                Guid.NewGuid(),
                Account.Id,
                movement,
                "Course Plan",
                Money.Create(100m, "USD").Value,
                Money.Create(100m, "USD").Value,
                null,
                0.25m,
                "pi_cap_1",
                now).Value;

            Store = new InMemoryAftercareStore(Purchase, Account, refundWindowDays);
            Repo = new InMemoryCaptureRepo();
            LedgerWriter = new RecordingLedgerWriter();
            Publisher = new RecordingPublishEndpoint();
            RefundProvider = new StubRefundProvider();
        }

        public MutableClock Clock { get; }
        public Guid TenantId { get; }
        public Guid StudentId { get; }
        public Guid FinanceUserId { get; }
        public ProviderConfiguration Account { get; }
        public Purchase Purchase { get; }
        public InMemoryAftercareStore Store { get; }
        public InMemoryCaptureRepo Repo { get; }
        public RecordingLedgerWriter LedgerWriter { get; }
        public RecordingPublishEndpoint Publisher { get; }
        public StubRefundProvider RefundProvider { get; }

        public ServiceProvider BuildServiceProvider()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IClock>(Clock);
            services.AddSingleton<IAftercareStore>(Store);
            services.AddSingleton<IPurchaseCaptureRepository>(Repo);
            services.AddSingleton<ILedgerWriter>(LedgerWriter);
            services.AddSingleton<IPublishEndpoint>(Publisher);
            services.AddSingleton<IRefundProvider>(RefundProvider);
            services.AddSingleton<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();
            services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(RequestRefund).Assembly));
            return services.BuildServiceProvider();
        }
    }

    private sealed class MutableClock(DateTime now) : IClock
    {
        public DateTime Now { get; private set; } = now;
        public void Advance(TimeSpan delta) => Now = Now.Add(delta);
        public void Set(DateTime value) => Now = value;
    }

    private sealed class StubRefundProvider : IRefundProvider
    {
        public string ProviderName => "stripe";
        public Func<ProviderRefundRequest, ErrorOr<ProviderRefundResult>> NextResult { get; set; } =
            req => new ProviderRefundResult($"re_{req.RefundId:N}");

        public Task<ErrorOr<ProviderRefundResult>> CreateRefundAsync(ProviderRefundRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(NextResult(request));
    }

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
            if (message is PurchaseAccessRevocationRequestedIntegrationEvent rev)
                Revocations.Add(rev);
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

    private sealed class InMemoryAftercareStore(Purchase purchase, ProviderConfiguration account, short? windowDays) : IAftercareStore
    {
        public short? RefundWindowDays { get; set; } = windowDays;
        public bool HasOpenDispute { get; set; }
        public bool HasPendingRefund { get; set; }
        public RefundabilitySnapshot? Snapshot { get; set; }
        public Dictionary<Guid, RefundRequest> Requests { get; } = [];
        public Dictionary<Guid, Refund> Refunds { get; } = [];

        public Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult(purchaseId == purchase.Id && tenantId == purchase.TenantId && userId == purchase.UserId
                ? new PurchaseProviderSnapshot(purchase, account.Provider.Value)
                : null);

        public Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult<Purchase?>(purchaseId == purchase.Id ? purchase : null);

        public Task UpdatePurchaseAsync(Purchase updated, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(Guid purchaseId, Guid? excludeRefundId, CancellationToken cancellationToken)
        {
            if (Snapshot is not null)
                return Task.FromResult(Snapshot);

            var pendingAndSucceeded = Refunds.Values
                .Where(r => r.PurchaseId == purchaseId && r.Status is RefundStatus.Pending or RefundStatus.Succeeded)
                .Sum(r => r.Amount.Amount);
            var succeededExcluding = Refunds.Values
                .Where(r => r.PurchaseId == purchaseId && r.Status == RefundStatus.Succeeded && r.Id != excludeRefundId)
                .Sum(r => r.Amount.Amount);

            return Task.FromResult(new RefundabilitySnapshot(pendingAndSucceeded, 0m, succeededExcluding, 0m));
        }

        public Task<int?> GetAcademyRefundWindowDaysAsync(Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<int?>(RefundWindowDays);

        public Task<bool> HasOpenDisputeAsync(Guid purchaseId, CancellationToken cancellationToken) => Task.FromResult(HasOpenDispute);
        public Task<bool> HasOpenRefundRequestAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult(Requests.Values.Any(r => r.PurchaseId == purchaseId && r.Status == RefundRequestStatus.Requested));
        public Task<bool> HasPendingRefundAsync(Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult(HasPendingRefund || Refunds.Values.Any(r => r.PurchaseId == purchaseId && r.Status == RefundStatus.Pending));

        public Task<RefundRequest?> LockRefundRequestAsync(Guid refundRequestId, CancellationToken cancellationToken) =>
            Task.FromResult(Requests.GetValueOrDefault(refundRequestId));
        public Task AddRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken)
        {
            Requests[refundRequest.Id] = refundRequest;
            return Task.CompletedTask;
        }
        public Task UpdateRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken)
        {
            Requests[refundRequest.Id] = refundRequest;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RefundRequestItem>> ListStudentPurchaseRefundRequestsAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);
        public Task<IReadOnlyList<RefundRequestItem>> ListStudentRefundRequestsAsync(Guid tenantId, Guid userId, string? status, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);
        public Task<IReadOnlyList<RefundRequestItem>> ListPlatformRefundRequestsAsync(Guid? tenantId, Guid? purchaseId, string? status, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefundRequestItem>>([]);

        public Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) => Task.FromResult<Refund?>(null);
        public Task<Refund?> LockRefundAsync(Guid refundId, CancellationToken cancellationToken) =>
            Task.FromResult(Refunds.GetValueOrDefault(refundId));
        public Task<Refund?> FindRefundByIdAsync(Guid refundId, CancellationToken cancellationToken) =>
            Task.FromResult(Refunds.GetValueOrDefault(refundId));
        public Task<Refund?> FindRefundByExternalIdAsync(Guid providerAccountId, string externalRefundId, CancellationToken cancellationToken) =>
            Task.FromResult(Refunds.Values.FirstOrDefault(r => r.ProviderAccountId == providerAccountId && r.ExternalRefundId == externalRefundId));
        public Task AddRefundAsync(Refund refund, CancellationToken cancellationToken)
        {
            Refunds[refund.Id] = refund;
            return Task.CompletedTask;
        }
        public Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken)
        {
            Refunds[refund.Id] = refund;
            return Task.CompletedTask;
        }

        public Task<ProviderAccountRefundSnapshot?> GetProviderAccountForRefundAsync(Guid providerAccountId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderAccountRefundSnapshot?>(providerAccountId == account.Id
                ? new ProviderAccountRefundSnapshot(account.Id, account.Provider.Value, account.CredentialSecretName, account.Environment.ToString(), account.ExternalAccountId)
                : null);

        public Task<string?> GetPurchaseProductArnAsync(Guid productId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("az:course:t:c/1/plan/1");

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
        public Task<Dispute?> FindDisputeByExternalIdAsync(Guid providerAccountId, string externalDisputeId, CancellationToken cancellationToken) => Task.FromResult<Dispute?>(null);
        public Task<Dispute?> LockDisputeAsync(Guid disputeId, CancellationToken cancellationToken) => Task.FromResult<Dispute?>(null);
        public Task AddDisputeAsync(Dispute dispute, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UpdateDisputeAsync(Dispute dispute, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Guid?> FindLedgerEntryIdByDisputeAndTypeAsync(Guid disputeId, LedgerEntryType entryType, CancellationToken cancellationToken) => Task.FromResult<Guid?>(null);
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task AddReconciliationFindingAsync(Guid? providerAccountId, string runKind, string severity, string findingKind, Guid? aggregateId, string detail, DateTime now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
