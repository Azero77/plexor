using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Ledger;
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

namespace Payments.UnitTests.Application;

public sealed class ManualCorrectionApplicationTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 14, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AccountPolicy_rejects_Bank_and_Cash_accounts()
    {
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var cashId = Guid.NewGuid();
        var feeId = Guid.NewGuid();

        var accounts = new Dictionary<Guid, LedgerAccountSummary>
        {
            [bankId] = new(bankId, LedgerAccountRole.Bank, null, null, "USD", true),
            [cashId] = new(cashId, LedgerAccountRole.Cash, null, null, "USD", true),
            [feeId] = new(feeId, LedgerAccountRole.ProviderFees, null, providerAccountId, "USD", true)
        };

        var bankLines = new[]
        {
            new ManualAdjustmentLine(bankId, LedgerDirection.Debit, Money.Create(10m, "USD").Value),
            new ManualAdjustmentLine(feeId, LedgerDirection.Credit, Money.Create(10m, "USD").Value)
        };
        var bankResult = ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(
            tenantId, providerAccountId, "USD", bankLines, accounts);
        bankResult.IsError.Should().BeTrue();
        bankResult.FirstError.Code.Should().Be("ManualCorrection.ForbiddenAccountRole");

        var cashLines = new[]
        {
            new ManualAdjustmentLine(cashId, LedgerDirection.Debit, Money.Create(10m, "USD").Value),
            new ManualAdjustmentLine(feeId, LedgerDirection.Credit, Money.Create(10m, "USD").Value)
        };
        var cashResult = ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(
            tenantId, providerAccountId, "USD", cashLines, accounts);
        cashResult.IsError.Should().BeTrue();
        cashResult.FirstError.Code.Should().Be("ManualCorrection.ForbiddenAccountRole");
    }

    [Fact]
    public void AccountPolicy_rejects_cross_tenant_and_cross_provider_and_cross_currency_accounts()
    {
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var otherProviderId = Guid.NewGuid();
        var feeId = Guid.NewGuid();
        var otherTenantPayableId = Guid.NewGuid();
        var otherProviderFeeId = Guid.NewGuid();
        var eurFeeId = Guid.NewGuid();

        var accounts = new Dictionary<Guid, LedgerAccountSummary>
        {
            [feeId] = new(feeId, LedgerAccountRole.ProviderFees, null, providerAccountId, "USD", true),
            [otherTenantPayableId] = new(otherTenantPayableId, LedgerAccountRole.AcademyPayable, otherTenantId, providerAccountId, "USD", true),
            [otherProviderFeeId] = new(otherProviderFeeId, LedgerAccountRole.ProviderFees, null, otherProviderId, "USD", true),
            [eurFeeId] = new(eurFeeId, LedgerAccountRole.ProviderFees, null, providerAccountId, "EUR", true)
        };

        ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(tenantId, providerAccountId, "USD",
            [new(otherTenantPayableId, LedgerDirection.Debit, Money.Create(5m, "USD").Value), new(feeId, LedgerDirection.Credit, Money.Create(5m, "USD").Value)],
            accounts).FirstError.Code.Should().Be("ManualCorrection.TenantMismatch");

        ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(tenantId, providerAccountId, "USD",
            [new(otherProviderFeeId, LedgerDirection.Debit, Money.Create(5m, "USD").Value), new(feeId, LedgerDirection.Credit, Money.Create(5m, "USD").Value)],
            accounts).FirstError.Code.Should().Be("ManualCorrection.ProviderAccountMismatch");

        ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(tenantId, providerAccountId, "USD",
            [new(eurFeeId, LedgerDirection.Debit, Money.Create(5m, "USD").Value), new(feeId, LedgerDirection.Credit, Money.Create(5m, "USD").Value)],
            accounts).FirstError.Code.Should().Be("ManualCorrection.CurrencyMismatch");
    }

    [Fact]
    public async Task ResolveManualCorrection_posts_ManualAdjustment_and_replays_idempotently()
    {
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        var resolverId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var revenueId = Guid.NewGuid();

        var store = new ManualCorrectionFakeStore();
        store.Accounts[payableId] = new(payableId, LedgerAccountRole.AcademyPayable, tenantId, providerAccountId, "USD", true);
        store.Accounts[revenueId] = new(revenueId, LedgerAccountRole.PlatformRevenue, null, providerAccountId, "USD", true);

        var ledgerWriter = new CapturingLedgerWriter();
        var clock = new FixedClock(Now);

        var lines = new[]
        {
            new ManualAdjustmentLine(payableId, LedgerDirection.Debit, Money.Create(15m, "USD").Value),
            new ManualAdjustmentLine(revenueId, LedgerDirection.Credit, Money.Create(15m, "USD").Value)
        };
        var reviewCase = PaymentReviewCase.OpenManualCorrection(
            Guid.NewGuid(), tenantId, providerAccountId, Money.Create(15m, "USD").Value,
            lines, makerId, null, "ev-adj-1", Now).Value;
        reviewCase.Approve(checkerId, Now.AddMinutes(1)).IsError.Should().BeFalse();
        store.Cases[reviewCase.Id] = reviewCase;

        var handler = new ResolveManualCorrectionHandler(store, ledgerWriter, clock);

        var first = await handler.Handle(new ResolveManualCorrection(reviewCase.Id, resolverId, "Fix commission split"), CancellationToken.None);
        first.IsError.Should().BeFalse();
        first.Value.IsDuplicate.Should().BeFalse();
        ledgerWriter.Postings.Should().HaveCount(1);

        var posting = ledgerWriter.Postings[0];
        posting.Type.Should().Be(LedgerEntryType.ManualAdjustment);
        posting.TenantId.Should().Be(tenantId);
        posting.ProviderAccountId.Should().Be(providerAccountId);
        posting.PaymentReviewCaseId.Should().Be(reviewCase.Id);
        posting.CreatedByUserId.Should().Be(resolverId);
        posting.Lines.Should().HaveCount(2);

        store.LedgerEntryByCaseId[reviewCase.Id] = first.Value.LedgerEntryId;

        var replay = await handler.Handle(new ResolveManualCorrection(reviewCase.Id, resolverId, "Fix commission split"), CancellationToken.None);
        replay.IsError.Should().BeFalse();
        replay.Value.IsDuplicate.Should().BeTrue();
        replay.Value.LedgerEntryId.Should().Be(first.Value.LedgerEntryId);
        ledgerWriter.Postings.Should().HaveCount(1);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class CapturingLedgerWriter : ILedgerWriter
    {
        public List<LedgerPosting> Postings { get; } = [];

        public Task<Guid> PostAsync(LedgerPosting posting, CancellationToken cancellationToken)
        {
            Postings.Add(posting);
            return Task.FromResult(posting.Id);
        }
    }

    private sealed class ManualCorrectionFakeStore : IFinanceReviewStore
    {
        public Dictionary<Guid, PaymentReviewCase> Cases { get; } = [];
        public Dictionary<Guid, LedgerAccountSummary> Accounts { get; } = [];
        public Dictionary<Guid, Guid> LedgerEntryByCaseId { get; } = [];
        public List<string> Audits { get; } = [];

        public Task<PaymentReviewCase?> GetReviewCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(Cases.GetValueOrDefault(caseId));

        public Task<PaymentReviewCase?> LockReviewCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            GetReviewCaseAsync(caseId, cancellationToken);

        public Task UpdateReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken)
        {
            Cases[reviewCase.Id] = reviewCase;
            return Task.CompletedTask;
        }

        public Task<Guid?> FindLedgerEntryIdByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken) =>
            Task.FromResult(LedgerEntryByCaseId.TryGetValue(reviewCaseId, out var id) ? (Guid?)id : null);

        public Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> GetLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, LedgerAccountSummary>>(
                Accounts.Where(kv => accountIds.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value));

        public Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> LockLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            GetLedgerAccountsAsync(providerAccountId, accountIds, cancellationToken);

        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken)
        {
            Audits.Add(action);
            return Task.FromResult(Guid.NewGuid());
        }

        public Task FlushPendingRowsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProviderTransaction?> GetMovementByIdAsync(Guid movementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<ProviderTransaction?> LockIncomingMovementAsync(Guid movementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<ProviderTransaction?> FindMovementByExternalIdAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task LockMovementIdentityAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<bool> IsOutgoingMovementLinkedAsync(Guid movementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<bool> HasOpenCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<bool> HasApprovedOrResolvedApplyCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<UnappliedBalanceSnapshot> GetUnappliedBalanceSnapshotAsync(Guid incomingMovementId, Guid? excludeCaseId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<bool> HasUnappliedReceiptLedgerEntryAsync(Guid incomingMovementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<CheckoutSession?> LockCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<CheckoutSession?> LockPendingSessionForUserProductAsync(Guid userId, Guid productId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Guid?> FindSessionTenantByExternalCheckoutAsync(Guid providerAccountId, string externalCheckoutId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<RouteAccountSnapshot?> GetRouteSnapshotAsync(Guid routeId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Purchase?> GetPurchaseByIdAsync(Guid purchaseId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task EnsureAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, DateTime now, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetApplyUnappliedAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReturnUnappliedAccountsAsync(Guid providerAccountId, string currency, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<UnappliedTransactionsPage> ListUnappliedTransactionsAsync(Guid? tenantId, Guid? providerAccountId, bool onlyWithRemainingBalance, int page, int pageSize, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<PaymentReviewCasesPage> ListReviewCasesAsync(Guid? tenantId, PaymentReviewCaseStatus? status, PaymentReviewCaseType? type, Guid? providerAccountId, int page, int pageSize, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<PaymentReviewCaseDto?> GetReviewCaseDtoAsync(Guid caseId, CancellationToken cancellationToken) => throw new NotImplementedException();
    }
}
