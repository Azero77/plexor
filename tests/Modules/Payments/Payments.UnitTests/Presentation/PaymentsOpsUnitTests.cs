using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using FluentAssertions;

namespace Payments.UnitTests.Presentation;

public sealed class PaymentsOpsUnitTests
{
    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now { get; } = now;
    }

    private sealed class StubReadStore : IPaymentsReadStore
    {
        public (string? ProviderName, string? State, DateTime? FromUtc, DateTime? ToUtc, int Page, int PageSize)? LastWebhookQuery { get; private set; }
        public (Guid? TenantId, Guid? ProviderAccountId, string? Currency, int Page, int PageSize)? LastSettlementQuery { get; private set; }

        public Task<ProductCatalogPage> ListTenantProductsAsync(Guid tenantId, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<AcademyPaymentSettingsDto?> GetAcademyPaymentSettingsAsync(Guid tenantId, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<(IReadOnlyList<RegisteredPaymentProviderDto> Providers, IReadOnlyList<ProviderAccountDto> Accounts)> ListPaymentProvidersAsync(CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<PurchasePage> ListStudentPurchasesAsync(Guid tenantId, Guid userId, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<PurchaseDetail?> GetStudentPurchaseAsync(Guid tenantId, Guid userId, Guid purchaseId, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<IReadOnlyList<ProviderDirectoryAccountDto>> ListProviderDirectoryAsync(bool includeSecretNames, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<PagedResult<LedgerAccountDto>> ListLedgerAccountsAsync(Guid? tenantId, Guid? providerAccountId, string? currency, string? role, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<PagedResult<RefundSummaryDto>> ListRefundsAsync(Guid? tenantId, Guid? purchaseId, Guid? providerAccountId, string? status, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<PagedResult<WebhookEventSummaryDto>> ListWebhookEventsAsync(
            string? providerName, string? state, DateTime? fromUtc, DateTime? toUtc, int page, int pageSize, CancellationToken ct)
        {
            LastWebhookQuery = (providerName, state, fromUtc, toUtc, page, pageSize);
            return Task.FromResult(new PagedResult<WebhookEventSummaryDto>([], 0, page, pageSize));
        }

        public Task<PagedResult<SettlementDto>> ListSettlementsAsync(
            Guid? tenantId, Guid? providerAccountId, string? currency, int page, int pageSize, CancellationToken ct)
        {
            LastSettlementQuery = (tenantId, providerAccountId, currency, page, pageSize);
            return Task.FromResult(new PagedResult<SettlementDto>([], 0, page, pageSize));
        }
    }

    private sealed class StubConfigRepository : IPaymentConfigurationRepository
    {
        public ProviderConfiguration? Account { get; set; }
        public ProviderConfiguration? UpdatedAccount { get; private set; }
        public List<(Guid? TenantId, Guid AggregateId, string Action, string PayloadJson, DateTime OccurredAt)> Audits { get; } = [];

        public Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken ct) => throw new NotImplementedException();
        public Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken ct) => throw new NotImplementedException();
        public Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken ct) => throw new NotImplementedException();
        public Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult(Account is not null && Account.Id == providerAccountId ? Account : null);
        public Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken ct) => throw new NotImplementedException();
        public Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken ct)
        {
            UpdatedAccount = configuration;
            return Task.CompletedTask;
        }
        public Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency, DateTime now, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken ct)
        {
            Audits.Add((tenantId, aggregateId, action, payloadJson, occurredAt));
            return Task.FromResult(Guid.NewGuid());
        }
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListWebhookEventsHandler_rejects_invalid_pagination(int page, int pageSize)
    {
        var handler = new ListWebhookEventsHandler(new StubReadStore());
        var res = await handler.Handle(new ListWebhookEvents(null, null, null, null, page, pageSize), CancellationToken.None);
        res.IsError.Should().BeTrue();
        res.FirstError.Code.Should().Be("Payments.Pagination");
    }

    [Fact]
    public async Task ListWebhookEventsHandler_validates_state_date_range_and_normalizes_filters()
    {
        var store = new StubReadStore();
        var handler = new ListWebhookEventsHandler(store);

        var badState = await handler.Handle(new ListWebhookEvents(null, "UnknownState", null, null, 1, 25), CancellationToken.None);
        badState.IsError.Should().BeTrue();
        badState.FirstError.Code.Should().Be("Webhook.State");

        var from = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var badRange = await handler.Handle(new ListWebhookEvents(null, null, from, to, 1, 25), CancellationToken.None);
        badRange.IsError.Should().BeTrue();
        badRange.FirstError.Code.Should().Be("Payments.DateRange");

        var pendingOk = await handler.Handle(new ListWebhookEvents(" Stripe ", "pending", to, from, 2, 10), CancellationToken.None);
        pendingOk.IsError.Should().BeFalse();
        store.LastWebhookQuery!.Value.ProviderName.Should().Be("stripe");
        store.LastWebhookQuery!.Value.State.Should().Be("Pending");
        store.LastWebhookQuery!.Value.Page.Should().Be(2);
        store.LastWebhookQuery!.Value.PageSize.Should().Be(10);

        var failedOk = await handler.Handle(new ListWebhookEvents("sham-cash", "FAILED", null, null, 1, 25), CancellationToken.None);
        failedOk.IsError.Should().BeFalse();
        store.LastWebhookQuery!.Value.ProviderName.Should().Be("sham-cash");
        store.LastWebhookQuery!.Value.State.Should().Be("Failed");
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    public async Task ListSettlementsHandler_rejects_invalid_pagination(int page, int pageSize)
    {
        var handler = new ListSettlementsHandler(new StubReadStore());
        var res = await handler.Handle(new ListSettlements(null, null, null, page, pageSize), CancellationToken.None);
        res.IsError.Should().BeTrue();
        res.FirstError.Code.Should().Be("Payments.Pagination");
    }

    [Fact]
    public async Task ListSettlementsHandler_validates_and_normalizes_currency()
    {
        var store = new StubReadStore();
        var handler = new ListSettlementsHandler(store);

        var badCurrency = await handler.Handle(new ListSettlements(null, null, "US", 1, 25), CancellationToken.None);
        badCurrency.IsError.Should().BeTrue();
        badCurrency.FirstError.Code.Should().Be("Payments.Currency");

        var tenantId = Guid.CreateVersion7();
        var providerAccountId = Guid.CreateVersion7();
        var ok = await handler.Handle(new ListSettlements(tenantId, providerAccountId, " usd ", 1, 50), CancellationToken.None);
        ok.IsError.Should().BeFalse();
        store.LastSettlementQuery!.Value.TenantId.Should().Be(tenantId);
        store.LastSettlementQuery!.Value.ProviderAccountId.Should().Be(providerAccountId);
        store.LastSettlementQuery!.Value.Currency.Should().Be("USD");
        store.LastSettlementQuery!.Value.Page.Should().Be(1);
        store.LastSettlementQuery!.Value.PageSize.Should().Be(50);
    }

    [Fact]
    public void ProviderConfiguration_UpdateDetails_validates_and_updates_only_supplied_fields()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var account = ProviderConfiguration.ConfigureAccount(
            Guid.CreateVersion7(),
            ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test,
            "acct_old",
            ProviderAccountStatus.Active,
            "stripe/old/cred",
            "stripe/old/hook",
            now.AddDays(-1)).Value;

        var empty = account.UpdateDetails(null, null, null, now);
        empty.IsError.Should().BeTrue();
        empty.FirstError.Code.Should().Be("ProviderAccount.NoChanges");

        var blankCred = account.UpdateDetails(null, "   ", null, now);
        blankCred.IsError.Should().BeTrue();
        blankCred.FirstError.Code.Should().Be("ProviderAccount.SecretReference");

        var immutableChange = account.UpdateDetails("acct_different", null, null, now);
        immutableChange.IsError.Should().BeTrue();
        immutableChange.FirstError.Code.Should().Be("ProviderAccount.IdentityImmutable");

        var updated = account.UpdateDetails("acct_old", " stripe/new/cred ", null, now);
        updated.IsError.Should().BeFalse();
        account.ExternalAccountId.Should().Be("acct_old");
        account.CredentialSecretName.Should().Be("stripe/new/cred");
        account.WebhookSecretName.Should().Be("stripe/old/hook");
        account.UpdatedAt.Should().Be(now);
    }

    [Fact]
    public async Task UpdateProviderAccountHandler_handles_empty_missing_and_audited_rotation()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var actorId = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var repo = new StubConfigRepository
        {
            Account = ProviderConfiguration.ConfigureAccount(
                accountId,
                ProviderName.Create("sham-cash").Value,
                ProviderEnvironment.Test,
                "sc_old",
                ProviderAccountStatus.Active,
                "shamcash/old/cred",
                "shamcash/old/hook",
                now.AddDays(-1)).Value
        };

        var handler = new UpdateProviderAccountHandler(repo, new FixedClock(now));

        var noChanges = await handler.Handle(new UpdateProviderAccount(accountId, null, null, null, actorId), CancellationToken.None);
        noChanges.IsError.Should().BeTrue();
        noChanges.FirstError.Code.Should().Be("ProviderAccount.NoChanges");

        var missing = await handler.Handle(new UpdateProviderAccount(Guid.CreateVersion7(), "sc_new", null, null, actorId), CancellationToken.None);
        missing.IsError.Should().BeTrue();
        missing.FirstError.Code.Should().Be("ProviderAccount.NotFound");

        var immutableConflict = await handler.Handle(
            new UpdateProviderAccount(accountId, "sc_different", "shamcash/new/cred", null, actorId),
            CancellationToken.None);
        immutableConflict.IsError.Should().BeTrue();
        immutableConflict.FirstError.Code.Should().Be("ProviderAccount.IdentityImmutable");

        var ok = await handler.Handle(
            new UpdateProviderAccount(accountId, "sc_old", "shamcash/new/cred", "shamcash/new/hook", actorId),
            CancellationToken.None);
        ok.IsError.Should().BeFalse();
        ok.Value.ExternalAccountId.Should().Be("sc_old");
        ok.Value.CredentialSecretName.Should().Be("shamcash/new/cred");
        ok.Value.WebhookSecretName.Should().Be("shamcash/new/hook");
        repo.UpdatedAccount.Should().NotBeNull();
        repo.Audits.Should().HaveCount(1);
        repo.Audits[0].Action.Should().Be("ProviderAccountUpdated");
        repo.Audits[0].AggregateId.Should().Be(accountId);
        repo.Audits[0].PayloadJson.Should().Contain("shamcash/new/cred");
    }
}
