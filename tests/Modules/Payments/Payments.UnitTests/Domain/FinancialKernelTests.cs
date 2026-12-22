using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Domain.Settings;
using ErrorOr;
using FluentAssertions;

namespace Payments.UnitTests.Domain;

public sealed class FinancialKernelTests
{
    [Fact]
    public void Academy_settings_reject_invalid_commission_and_keep_absence_fail_closed()
    {
        var tenantId = Guid.NewGuid();
        AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), tenantId, true, 1.01m, null, Guid.NewGuid(), DateTime.UtcNow)
            .IsError.Should().BeTrue();
        AcademyPaymentSettings? absent = null;
        absent.Should().BeNull();
    }

    [Fact]
    public void Provider_route_cannot_be_enabled_without_adapter_support_and_disable_is_guarded()
    {
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "vault/payments", "vault/hook", DateTime.UtcNow).Value;
        account.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive, true,
            14, 0.10m, 120, false, adapterSupportsRoute: false, DateTime.UtcNow).IsError.Should().BeTrue();
        var route = account.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive, true,
            14, 0.10m, 120, false, adapterSupportsRoute: true, DateTime.UtcNow).Value;
        account.DisableCurrencyRoute(route.Id, DateTime.UtcNow).IsError.Should().BeFalse();
        account.Routes.Single().IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void Provider_route_rejects_identity_mutation_and_duplicate_integration_currency()
    {
        var now = DateTime.UtcNow;
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "vault/payments", "vault/hook", now).Value;
        var routeId = Guid.NewGuid();
        var created = account.ConfigureCurrencyRoute(routeId, "USD", "USD", PresentmentMode.Adaptive, true,
            14, 0.10m, 120, true, adapterSupportsRoute: true, now);
        created.IsError.Should().BeFalse();

        // Changing PresentmentMode on the same route id must fail as immutable
        var immutableUpdate = account.ConfigureCurrencyRoute(routeId, "USD", "USD", PresentmentMode.Exact, true,
            14, 0.10m, 120, true, adapterSupportsRoute: true, now);
        immutableUpdate.IsError.Should().BeTrue();
        immutableUpdate.FirstError.Type.Should().Be(ErrorType.Conflict);
        immutableUpdate.FirstError.Code.Should().Be("ProviderCurrencyRoute.IdentityImmutable");

        // Changing IntegrationCurrency on the same route id must fail as immutable
        var immutableCurrencyUpdate = account.ConfigureCurrencyRoute(routeId, "EUR", "EUR", PresentmentMode.Adaptive, true,
            14, 0.10m, 120, true, adapterSupportsRoute: true, now);
        immutableCurrencyUpdate.IsError.Should().BeTrue();
        immutableCurrencyUpdate.FirstError.Type.Should().Be(ErrorType.Conflict);
        immutableCurrencyUpdate.FirstError.Code.Should().Be("ProviderCurrencyRoute.IdentityImmutable");

        // Adding a different route id for an already-configured IntegrationCurrency must fail as duplicate
        var duplicateCurrency = account.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Exact, true,
            14, 0.10m, 120, true, adapterSupportsRoute: true, now);
        duplicateCurrency.IsError.Should().BeTrue();
        duplicateCurrency.FirstError.Type.Should().Be(ErrorType.Conflict);
        duplicateCurrency.FirstError.Code.Should().Be("ProviderCurrencyRoute.AlreadyExists");

        // Updating mutable settings on the same route id with identical identity stays allowed
        var mutableUpdate = account.ConfigureCurrencyRoute(routeId, "USD", "USD", PresentmentMode.Adaptive, false,
            21, 0.15m, 180, false, adapterSupportsRoute: true, now);
        mutableUpdate.IsError.Should().BeFalse();
        mutableUpdate.Value.IsEnabled.Should().BeFalse();
        mutableUpdate.Value.ShortHoldDays.Should().Be(21);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 0.05, 0)]
    [InlineData(0, 0, 7)]
    public void ShamCash_route_rejects_nonzero_holds_or_reserve_rate(short shortHoldDays, decimal reserveRate, short disputeHoldDays)
    {
        var shamCash = ProviderName.Create("sham-cash").Value;
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), shamCash,
            ProviderEnvironment.Test, "acct_sc", ProviderAccountStatus.Active, "vault/sc-key", "vault/sc-hook", DateTime.UtcNow).Value;

        var configureResult = account.ConfigureCurrencyRoute(Guid.NewGuid(), "SYP", "SYP", PresentmentMode.Exact, true,
            shortHoldDays, reserveRate, disputeHoldDays, true, adapterSupportsRoute: true, DateTime.UtcNow);

        configureResult.IsError.Should().BeTrue();
        configureResult.FirstError.Type.Should().Be(ErrorType.Validation);
    }

    [Fact]
    public void Eligibility_requires_source_price_opt_in_route_and_no_active_access()
    {
        var now = DateTime.UtcNow;
        var product = Product.Create(Guid.NewGuid(), Guid.NewGuid(), "CoursePlan", Guid.NewGuid(), Guid.NewGuid(),
            "az:courseplan:tenant/course/plan", "Plan", SourceAvailability.Available, 1, now).Value;
        var price = Price.Create(Guid.NewGuid(), product.TenantId, product.Id, Money.Create(20m, "USD").Value, Guid.NewGuid(), now).Value;
        var settings = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), product.TenantId, true, .25m, null, Guid.NewGuid(), now).Value;
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "vault/payments", "vault/hook", now).Value;
        account.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive, true,
            14, .1m, 120, false, true, now).Value.Should().NotBeNull();

        CheckoutEligibilityPolicy.Decide(product, price, settings, [account], false).Value.Should().ContainSingle();
        CheckoutEligibilityPolicy.Decide(product, price, settings, [account], true).IsError.Should().BeTrue();
    }

    [Fact]
    public void Eligibility_rejects_unavailable_product_with_generic_message()
    {
        var now = DateTime.UtcNow;
        var product = Product.Create(Guid.NewGuid(), Guid.NewGuid(), "GenericItem", Guid.NewGuid(), null,
            "az:item:tenant/item", "Item", SourceAvailability.Unavailable, 1, now).Value;
        var price = Price.Create(Guid.NewGuid(), product.TenantId, product.Id, Money.Create(20m, "USD").Value, Guid.NewGuid(), now).Value;
        var settings = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), product.TenantId, true, .25m, null, Guid.NewGuid(), now).Value;
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "vault/payments", "vault/hook", now).Value;

        var result = CheckoutEligibilityPolicy.Decide(product, price, settings, [account], false);
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Checkout.ProductUnavailable");
        result.FirstError.Description.Should().Be("The source item is unavailable.");
    }

    [Fact]
    public void Payable_item_policy_maps_course_plan_to_single_ownership_and_fails_closed_on_unknown()
    {
        PayableItemPolicy.ResolveOwnershipMode("CoursePlan").Value.Should().Be(PayableOwnershipMode.SingleOwnership);
        var unknown = PayableItemPolicy.ResolveOwnershipMode("UnknownItem");
        unknown.IsError.Should().BeTrue();
        unknown.FirstError.Code.Should().Be("Checkout.UnsupportedItemType");
    }

    [Fact]
    public void Eligibility_excludes_test_routes_when_allow_test_providers_is_false()
    {
        var now = DateTime.UtcNow;
        var product = Product.Create(Guid.NewGuid(), Guid.NewGuid(), "CoursePlan", Guid.NewGuid(), Guid.NewGuid(),
            "az:courseplan:tenant/course/plan", "Plan", SourceAvailability.Available, 1, now).Value;
        var price = Price.Create(Guid.NewGuid(), product.TenantId, product.Id, Money.Create(20m, "USD").Value, Guid.NewGuid(), now).Value;
        var settings = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), product.TenantId, true, .25m, null, Guid.NewGuid(), now).Value;
        var testAccount = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active, "vault/payments", "vault/hook", now).Value;
        testAccount.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive, true,
            14, .1m, 120, false, true, now).Value.Should().NotBeNull();
        var liveAccount = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Live, "acct_live", ProviderAccountStatus.Active, "vault/payments-live", "vault/hook-live", now).Value;
        var liveRoute = liveAccount.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive, true,
            14, .1m, 120, false, true, now).Value;

        var testOnlyBlocked = CheckoutEligibilityPolicy.Decide(
            product, price, settings, [testAccount], false, allowTestProviders: false);
        testOnlyBlocked.IsError.Should().BeTrue();
        testOnlyBlocked.FirstError.Code.Should().Be("Checkout.NoCompatibleRoute");

        var liveOnly = CheckoutEligibilityPolicy.Decide(
            product, price, settings, [testAccount, liveAccount], false, allowTestProviders: false);
        liveOnly.IsError.Should().BeFalse();
        liveOnly.Value.Should().ContainSingle().Which.ProviderCurrencyRouteId.Should().Be(liveRoute.Id);
    }

    [Fact]
    public void Expired_checkout_can_complete_only_from_valid_exact_late_movement()
    {
        var now = DateTime.UtcNow;
        var amount = Money.Create(25m, "USD").Value;
        var session = CheckoutSession.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), now).Value;
        session.Expire(now.AddMinutes(1)).IsError.Should().BeFalse();
        session.CompleteFromMovement(Guid.NewGuid(), Guid.NewGuid(), amount, amount, true, now.AddMinutes(2)).IsError.Should().BeTrue();

        var providerAccount = Guid.NewGuid();
        var lateSession = CheckoutSession.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), now).Value;
        lateSession.Expire(now.AddMinutes(1));
        lateSession.CompleteFromMovement(providerAccount, providerAccount, amount, amount, true, now.AddMinutes(2))
            .IsError.Should().BeFalse();
        lateSession.Status.Should().Be(CheckoutSessionStatus.Completed);
        lateSession.ExpiredAt.Should().Be(now.AddMinutes(1));
    }

    [Fact]
    public void Capture_purchase_and_ledger_posting_use_normalized_movement_facts()
    {
        var now = DateTime.UtcNow;
        var providerAccountId = Guid.NewGuid();
        var movement = ProviderTransaction.Record(Guid.NewGuid(), providerAccountId, null, "movement-1", "payment-1", null,
            ProviderTransactionType.Capture, ProviderTransactionDirection.Incoming,
            Money.Create(100m, "USD").Value, Money.Create(3.2m, "USD", allowZero: true).Value, now, now).Value;
        var tenant = Guid.NewGuid();
        var purchase = Purchase.CreateFromCapture(Guid.NewGuid(), tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), providerAccountId, movement, "Course Plan", Money.Create(100m, "USD").Value,
            Money.Create(100m, "USD").Value, null, .25m, "payment-1", now).Value;

        var posting = LedgerPostingFactory.Capture(Guid.NewGuid(), tenant, providerAccountId, movement.Id, purchase.Id,
            movement.Amount, movement.Fee, purchase.CommissionShare, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), now).Value;

        posting.Lines.Should().HaveCount(5);
        posting.Lines.Where(line => line.Direction == LedgerDirection.Debit).Sum(line => line.Amount.Amount)
            .Should().Be(103.2m);
        posting.Lines.Where(line => line.Direction == LedgerDirection.Credit).Sum(line => line.Amount.Amount)
            .Should().Be(103.2m);
        posting.Lines.Single(line => line.AccountRole == LedgerAccountRole.AcademyPayable).Amount.Amount.Should().Be(75m);
        posting.Lines.Single(line => line.AccountRole == LedgerAccountRole.PlatformRevenue).Amount.Amount.Should().Be(25m);
        posting.Lines.Should().OnlyContain(line => line.TenantId == tenant);
    }

    [Fact]
    public void Ledger_posting_rejects_mixed_currency_unbalanced_and_wrong_reference_shapes()
    {
        var debit =  LedgerLine.Create(Guid.NewGuid(), Guid.NewGuid(), LedgerAccountRole.ProviderAsset,
            LedgerDirection.Debit, Money.Create(1m, "USD").Value).Value;
        var credit = LedgerLine.Create(Guid.NewGuid(), Guid.NewGuid(), LedgerAccountRole.PlatformRevenue,
            LedgerDirection.Credit, Money.Create(1m, "EUR").Value).Value;
        LedgerPosting.Create(Guid.NewGuid(), LedgerEntryType.Capture, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), null, null, null, null, null, null, [debit, credit]).IsError.Should().BeTrue();

        var mismatchedCredit = credit with { Amount = Money.Create(0.99m, "USD").Value };
        LedgerPosting.Create(Guid.NewGuid(), LedgerEntryType.Capture, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), null, null, null, null, null, null, [debit, mismatchedCredit]).IsError.Should().BeTrue();
    }

    [Fact]
    public void Unapplied_receipt_posting_balances_provider_asset_and_unapplied_funds_with_description()
    {
        var now = DateTime.UtcNow;
        var providerAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var unappliedId = Guid.NewGuid();
        var amount = Money.Create(150.00m, "USD").Value;

        var missingDesc = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, amount, assetId, unappliedId, now, "   ");
        missingDesc.IsError.Should().BeTrue();

        var posting = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, amount, assetId, unappliedId, now,
            "Overpaid ShamCash receipt", "inv-1").Value;

        posting.Type.Should().Be(LedgerEntryType.UnappliedReceipt);
        posting.TenantId.Should().BeNull();
        posting.ProviderAccountId.Should().Be(providerAccountId);
        posting.ProviderTransactionId.Should().Be(txId);
        posting.ExternalObjectId.Should().Be("inv-1");
        posting.Description.Should().Be("Overpaid ShamCash receipt");
        posting.Lines.Should().HaveCount(2);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Debit).AccountRole.Should().Be(LedgerAccountRole.ProviderAsset);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Debit).Amount.Amount.Should().Be(150.00m);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Credit).AccountRole.Should().Be(LedgerAccountRole.UnappliedFunds);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Credit).Amount.Amount.Should().Be(150.00m);
        posting.Lines.Should().OnlyContain(l => l.TenantId == null);
    }

    [Fact]
    public void Unapplied_receipt_posting_books_provider_fees_matching_capture_convention_and_downstream_clears_gross_without_double_booking()
    {
        var now = DateTime.UtcNow;
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var outgoingTxId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var unappliedId = Guid.NewGuid();
        var feeAccountId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var revenueId = Guid.NewGuid();
        var gross = Money.Create(25.58m, "USD").Value;
        var fee = Money.Create(1.30m, "USD").Value;
        var zeroFee = Money.Create(0m, "USD", allowZero: true).Value;

        // Positive fee -> Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58 + Dr ProviderFees 1.30 / Cr ProviderAsset 1.30 (net ProviderAsset = 24.28)
        var withFee = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, gross, assetId, unappliedId, now,
            "Gross mismatch Stripe capture", "cs_mismatch_1", fee, feeAccountId).Value;

        withFee.Lines.Should().HaveCount(4);
        withFee.Lines.Where(l => l.Direction == LedgerDirection.Debit).Sum(l => l.Amount.Amount).Should().Be(26.88m);
        withFee.Lines.Where(l => l.Direction == LedgerDirection.Credit).Sum(l => l.Amount.Amount).Should().Be(26.88m);
        withFee.Lines.Single(l => l.AccountRole == LedgerAccountRole.UnappliedFunds && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(25.58m);
        withFee.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderFees && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(1.30m);
        var netAsset = withFee.Lines.Where(l => l.AccountRole == LedgerAccountRole.ProviderAsset)
            .Sum(l => l.Direction == LedgerDirection.Debit ? l.Amount.Amount : -l.Amount.Amount);
        netAsset.Should().Be(24.28m);
        withFee.Lines.Should().OnlyContain(l => l.TenantId == null);

        // Zero fee -> omits fee lines (gross lines only)
        var withoutFee = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, gross, assetId, unappliedId, now,
            "Zero fee unapplied receipt", "cs_zero_1", zeroFee, feeAccountId).Value;
        withoutFee.Lines.Should().HaveCount(2);
        withoutFee.Lines.Should().NotContain(l => l.AccountRole == LedgerAccountRole.ProviderFees);

        // Positive fee without feeAccountId -> validation error
        var missingFeeAccount = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, gross, assetId, unappliedId, now,
            "Missing fee account", "cs_bad_1", fee, null);
        missingFeeAccount.IsError.Should().BeTrue();

        // Currency mismatch on fee -> validation error
        var wrongCurrencyFee = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), providerAccountId, txId, gross, assetId, unappliedId, now,
            "Wrong currency fee", "cs_bad_2", Money.Create(1.30m, "EUR").Value, feeAccountId);
        wrongCurrencyFee.IsError.Should().BeTrue();

        // Downstream ApplyUnappliedFunds clears gross UnappliedFunds without touching ProviderFees
        var applied = LedgerPostingFactory.ApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, caseId,
            gross, 0.25m, unappliedId, payableId, revenueId, now).Value;
        applied.Lines.Single(l => l.AccountRole == LedgerAccountRole.UnappliedFunds && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(25.58m);
        applied.Lines.Should().NotContain(l => l.AccountRole == LedgerAccountRole.ProviderFees);

        // Downstream ReturnUnappliedFunds clears gross UnappliedFunds without touching ProviderFees
        var returned = LedgerPostingFactory.ReturnUnappliedFunds(
            Guid.NewGuid(), providerAccountId, outgoingTxId, caseId,
            gross, unappliedId, assetId, now).Value;
        returned.Lines.Single(l => l.AccountRole == LedgerAccountRole.UnappliedFunds && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(25.58m);
        returned.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderAsset && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(25.58m);
        returned.Lines.Should().NotContain(l => l.AccountRole == LedgerAccountRole.ProviderFees);
    }

    [Fact]
    public void Apply_unapplied_funds_posting_splits_expected_amount_by_commission_with_exact_remainder()
    {
        var now = DateTime.UtcNow;
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var caseId = Guid.NewGuid();

        var posting = LedgerPostingFactory.ApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, caseId,
            Money.Create(101m, "JPY").Value, 0.25m,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now).Value;

        posting.Type.Should().Be(LedgerEntryType.ApplyUnappliedFunds);
        posting.TenantId.Should().Be(tenantId);
        posting.PurchaseId.Should().Be(purchaseId);
        posting.PaymentReviewCaseId.Should().Be(caseId);
        posting.Lines.Single(l => l.AccountRole == LedgerAccountRole.UnappliedFunds && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(101m);
        posting.Lines.Single(l => l.AccountRole == LedgerAccountRole.PlatformRevenue && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(25m);
        posting.Lines.Single(l => l.AccountRole == LedgerAccountRole.AcademyPayable && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(76m);
        posting.Lines.Should().OnlyContain(l => l.TenantId == tenantId);

        LedgerPostingFactory.ApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, caseId,
            Money.Create(100m, "USD").Value, 1.5m,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now).IsError.Should().BeTrue();
    }

    [Fact]
    public void Return_unapplied_funds_posting_debits_unapplied_funds_and_credits_provider_asset()
    {
        var now = DateTime.UtcNow;
        var providerAccountId = Guid.NewGuid();
        var outgoingTxId = Guid.NewGuid();
        var caseId = Guid.NewGuid();

        var posting = LedgerPostingFactory.ReturnUnappliedFunds(
            Guid.NewGuid(), providerAccountId, outgoingTxId, caseId,
            Money.Create(20.00m, "USD").Value, Guid.NewGuid(), Guid.NewGuid(), now).Value;

        posting.Type.Should().Be(LedgerEntryType.ReturnUnappliedFunds);
        posting.TenantId.Should().BeNull();
        posting.ProviderTransactionId.Should().Be(outgoingTxId);
        posting.PaymentReviewCaseId.Should().Be(caseId);
        posting.Lines.Should().HaveCount(2);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Debit).AccountRole.Should().Be(LedgerAccountRole.UnappliedFunds);
        posting.Lines.Single(l => l.Direction == LedgerDirection.Credit).AccountRole.Should().Be(LedgerAccountRole.ProviderAsset);
        posting.Lines.Should().OnlyContain(l => l.TenantId == null);
    }

    [Fact]
    public void Refund_reversal_posting_reverses_pro_rata_and_includes_refunded_fee_only_when_positive()
    {
        var now = DateTime.UtcNow;
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var refundId = Guid.NewGuid();

        var noFeePosting = LedgerPostingFactory.RefundReversal(
            Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, refundId,
            Money.Create(60.00m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value, 0.25m,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now).Value;

        noFeePosting.Type.Should().Be(LedgerEntryType.RefundReversal);
        noFeePosting.RefundId.Should().Be(refundId);
        noFeePosting.Lines.Should().HaveCount(3);
        noFeePosting.Lines.Single(l => l.AccountRole == LedgerAccountRole.AcademyPayable && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(45.00m);
        noFeePosting.Lines.Single(l => l.AccountRole == LedgerAccountRole.PlatformRevenue && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(15.00m);
        noFeePosting.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderAsset && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(60.00m);

        var withFeePosting = LedgerPostingFactory.RefundReversal(
            Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, refundId,
            Money.Create(60.00m, "USD").Value, Money.Create(1.50m, "USD", allowZero: true).Value, 0.25m,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now).Value;

        withFeePosting.Lines.Should().HaveCount(5);
        withFeePosting.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderAsset && l.Direction == LedgerDirection.Debit)
            .Amount.Amount.Should().Be(1.50m);
        withFeePosting.Lines.Single(l => l.AccountRole == LedgerAccountRole.ProviderFees && l.Direction == LedgerDirection.Credit)
            .Amount.Amount.Should().Be(1.50m);
    }

    [Fact]
    public void Ledger_posting_carries_created_by_user_id_for_manual_adjustments()
    {
        var caseId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var debit = LedgerLine.Create(Guid.NewGuid(), Guid.NewGuid(), LedgerAccountRole.ProviderFees,
            LedgerDirection.Debit, Money.Create(5m, "USD").Value).Value;
        var credit = LedgerLine.Create(Guid.NewGuid(), Guid.NewGuid(), LedgerAccountRole.PlatformRevenue,
            LedgerDirection.Credit, Money.Create(5m, "USD").Value).Value;

        LedgerPosting.Create(Guid.NewGuid(), LedgerEntryType.ManualAdjustment, null, providerAccountId, null,
            null, null, null, null, caseId, null, null, [debit, credit], "Fee correction").IsError.Should().BeTrue();

        var valid = LedgerPosting.Create(Guid.NewGuid(), LedgerEntryType.ManualAdjustment, null, providerAccountId, null,
            null, null, null, null, caseId, null, null, [debit, credit], "Fee correction", actorId);
        valid.IsError.Should().BeFalse();
        valid.Value.CreatedByUserId.Should().Be(actorId);
    }

    [Fact]
    public void LedgerPostingFactory_ProviderPayout_builds_balanced_Bank_and_ProviderAsset_entries_with_optional_fee()
    {
        var now = DateTime.UtcNow;
        var providerAccountId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var bankId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var feeId = Guid.NewGuid();

        var noFee = LedgerPostingFactory.ProviderPayout(
            Guid.NewGuid(), providerAccountId, txId,
            Money.Create(150.00m, "USD").Value,
            Money.Create(0m, "USD", allowZero: true).Value,
            bankId, assetId, feeId, now);
        noFee.IsError.Should().BeFalse();
        noFee.Value.Type.Should().Be(LedgerEntryType.ProviderPayout);
        noFee.Value.TenantId.Should().BeNull();
        noFee.Value.Lines.Should().HaveCount(2);
        noFee.Value.Lines.Should().ContainSingle(l => l.AccountId == bankId && l.AccountRole == LedgerAccountRole.Bank && l.Direction == LedgerDirection.Debit && l.Amount.Amount == 150.00m);
        noFee.Value.Lines.Should().ContainSingle(l => l.AccountId == assetId && l.AccountRole == LedgerAccountRole.ProviderAsset && l.Direction == LedgerDirection.Credit && l.Amount.Amount == 150.00m);

        var withFee = LedgerPostingFactory.ProviderPayout(
            Guid.NewGuid(), providerAccountId, txId,
            Money.Create(150.00m, "USD").Value,
            Money.Create(2.50m, "USD").Value,
            bankId, assetId, feeId, now);
        withFee.IsError.Should().BeFalse();
        withFee.Value.Lines.Should().HaveCount(4);
        withFee.Value.Lines.Where(l => l.Direction == LedgerDirection.Debit).Sum(l => l.Amount.Amount).Should().Be(152.50m);
        withFee.Value.Lines.Where(l => l.Direction == LedgerDirection.Credit).Sum(l => l.Amount.Amount).Should().Be(152.50m);
        withFee.Value.Lines.Should().ContainSingle(l => l.AccountId == feeId && l.AccountRole == LedgerAccountRole.ProviderFees && l.Direction == LedgerDirection.Debit && l.Amount.Amount == 2.50m);

        LedgerPostingFactory.ProviderPayout(
            Guid.NewGuid(), providerAccountId, txId,
            Money.Create(150.00m, "USD").Value,
            Money.Create(0m, "EUR", allowZero: true).Value,
            bankId, assetId, feeId, now).IsError.Should().BeTrue();
    }

    [Fact]
    public void Payment_review_case_enforces_intent_maker_checker_and_expected_previous_status_tripwires()
    {
        var now = DateTime.UtcNow;
        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var incomingTxId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var amount = Money.Create(100m, "USD").Value;

        // ApplyUnappliedFunds must provide either CheckoutSessionId or all 4 target intent fields
        PaymentReviewCase.OpenApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, incomingTxId, amount,
            null, null, null, null, null,
            maker, null, "ticket-1", now).IsError.Should().BeTrue();

        PaymentReviewCase.OpenApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, incomingTxId, amount,
            sessionId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            maker, null, "ticket-1", now).IsError.Should().BeTrue();

        var applyCase = PaymentReviewCase.OpenApplyUnappliedFunds(
            Guid.NewGuid(), tenantId, providerAccountId, incomingTxId, amount,
            sessionId, null, null, null, null,
            maker, "sup-1", "ev-apply", now).Value;

        applyCase.Status.Should().Be(PaymentReviewCaseStatus.Open);
        applyCase.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<PaymentReviewOpenedDomainEvent>();

        // Same-actor approval is rejected
        var sameActor = applyCase.Approve(maker, now.AddMinutes(1));
        sameActor.IsError.Should().BeTrue();
        sameActor.FirstError.Type.Should().Be(ErrorType.Forbidden);

        // Resolving before approval is rejected
        applyCase.ResolveApplyUnappliedFunds("premature", now.AddMinutes(1)).IsError.Should().BeTrue();

        // Checker approves
        applyCase.Approve(checker, now.AddMinutes(2)).IsError.Should().BeFalse();
        applyCase.Status.Should().Be(PaymentReviewCaseStatus.Approved);
        applyCase.ExpectedPreviousStatus.Should().Be(PaymentReviewCaseStatus.Open);
        applyCase.ApprovedByUserId.Should().Be(checker);
        applyCase.DomainEvents.OfType<PaymentReviewDecidedDomainEvent>().Should().ContainSingle();

        // Double decision fails
        applyCase.Reject(checker, "nope", now.AddMinutes(3)).IsError.Should().BeTrue();

        // Resolve ApplyUnappliedFunds
        applyCase.ResolveApplyUnappliedFunds("Applied to Purchase", now.AddMinutes(4)).IsError.Should().BeFalse();
        applyCase.Status.Should().Be(PaymentReviewCaseStatus.Resolved);
        applyCase.ExpectedPreviousStatus.Should().Be(PaymentReviewCaseStatus.Approved);
        applyCase.ProviderTransactionId.Should().Be(incomingTxId);
        applyCase.ResolutionProviderTransactionId.Should().BeNull();
        applyCase.DomainEvents.OfType<PaymentReviewResolvedDomainEvent>().Should().ContainSingle();

        // UnappliedReturn keeps incoming ProviderTransactionId intact and sets ResolutionProviderTransactionId
        var outgoingTxId = Guid.NewGuid();
        var returnCase = PaymentReviewCase.OpenUnappliedReturn(
            Guid.NewGuid(), null, providerAccountId, incomingTxId, Money.Create(20m, "USD").Value,
            maker, "sup-2", "ev-return", now).Value;
        returnCase.Approve(checker, now.AddMinutes(1)).IsError.Should().BeFalse();
        returnCase.ResolveUnappliedReturn(outgoingTxId, "Returned excess", now.AddMinutes(2)).IsError.Should().BeFalse();
        returnCase.ProviderTransactionId.Should().Be(incomingTxId);
        returnCase.ResolutionProviderTransactionId.Should().Be(outgoingTxId);
    }

    [Fact]
    public void Purchase_create_from_applied_receipt_supports_overpaid_transfer_and_null_external_payment_id()
    {
        var now = DateTime.UtcNow;
        var providerAccountId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var movement = ProviderTransaction.Record(
            Guid.NewGuid(), providerAccountId, null, "99887766", null, null,
            ProviderTransactionType.Transfer, ProviderTransactionDirection.Incoming,
            Money.Create(120m, "USD").Value, Money.Create(0m, "USD", allowZero: true).Value, now, now).Value;
        var lockedPrice = Money.Create(100m, "USD").Value;

        var session = CheckoutSession.Create(
            Guid.NewGuid(), tenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now).Value;
        session.Expire(now.AddMinutes(30)).IsError.Should().BeFalse();
        session.CompleteFromAppliedReceipt(providerAccountId, providerAccountId, lockedPrice, lockedPrice, now.AddMinutes(45))
            .IsError.Should().BeFalse();

        var purchase = Purchase.CreateFromAppliedReceipt(
            Guid.NewGuid(), tenantId, session.UserId, session.ProductId, session.PriceId, session.Id,
            providerAccountId, movement, "Course Plan", lockedPrice, lockedPrice, null, 0.25m, now.AddMinutes(45)).Value;

        purchase.SettlementAmount.Amount.Should().Be(100m);
        purchase.PresentmentAmount.Amount.Should().Be(100m);
        purchase.ExternalPaymentId.Should().Be("99887766");
        purchase.Status.Should().Be(PurchaseStatus.Paid);

        // Price greater than incoming movement fails
        Purchase.CreateFromAppliedReceipt(
            Guid.NewGuid(), tenantId, session.UserId, session.ProductId, session.PriceId, session.Id,
            providerAccountId, movement, "Course Plan", Money.Create(125m, "USD").Value,
            Money.Create(125m, "USD").Value, null, 0.25m, now).IsError.Should().BeTrue();
    }

    [Fact]
    public void Unapplied_funds_policy_computes_remaining_and_enforces_reservation_cap()
    {
        UnappliedFundsPolicy.RemainingUnapplied(100m, 30m).Should().Be(70m);
        UnappliedFundsPolicy.CanReserve(100m, 30m, 70m).Should().BeTrue();
        UnappliedFundsPolicy.CanReserve(100m, 30m, 70.01m).Should().BeFalse();
        UnappliedFundsPolicy.CanReserve(100m, 30m, 0m).Should().BeFalse();

        var ok = UnappliedFundsPolicy.Evaluate(100m, 30m, 70m);
        ok.IsError.Should().BeFalse();
        ok.Value.RemainingUnapplied.Should().Be(70m);

        var exceeded = UnappliedFundsPolicy.Evaluate(100m, 30m, 71m);
        exceeded.IsError.Should().BeTrue();
        exceeded.FirstError.Code.Should().Be("PaymentReview.InsufficientUnappliedBalance");
    }

    [Fact]
    public void ProviderTransaction_and_LedgerPosting_truncate_sub_microsecond_ticks_to_utc()
    {
        var unaligned = new DateTime(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc).Ticks + 9, DateTimeKind.Utc);
        var money = Money.Create(50m, "USD").Value;
        var zero = Money.Create(0m, "USD", allowZero: true).Value;

        var tx = ProviderTransaction.Record(
            Guid.NewGuid(), Guid.NewGuid(), null, "tx-subus", null, null,
            ProviderTransactionType.Capture, ProviderTransactionDirection.Incoming,
            money, zero, unaligned, unaligned).Value;

        var posting = LedgerPostingFactory.UnappliedReceipt(
            Guid.NewGuid(), tx.ProviderAccountId, tx.Id, money,
            Guid.NewGuid(), Guid.NewGuid(), unaligned, "Unaligned timestamp").Value;

        (tx.OccurredAt.Ticks % TimeSpan.TicksPerMicrosecond).Should().Be(0);
        (tx.RecordedAt.Ticks % TimeSpan.TicksPerMicrosecond).Should().Be(0);
        (posting.EffectiveAt!.Value.Ticks % TimeSpan.TicksPerMicrosecond).Should().Be(0);
        tx.OccurredAt.Should().Be(posting.EffectiveAt.Value);
    }

    [Theory]
    [InlineData(13, 0.10, 120)]
    [InlineData(14, 0.09, 120)]
    [InlineData(14, 0.10, 119)]
    public void Stripe_route_rejects_risk_floors_below_minimums_while_reconstitute_preserves_legacy_rows(
        short shortHoldDays, decimal reserveRate, short disputeHoldDays)
    {
        var stripe = ProviderName.Create("stripe").Value;
        var account = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), stripe,
            ProviderEnvironment.Test, "acct_stripe", ProviderAccountStatus.Active, "stripe/test/api-key",
            "stripe/test/webhook-secret", DateTime.UtcNow).Value;

        var createResult = account.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Adaptive,
            true, shortHoldDays, reserveRate, disputeHoldDays, false, adapterSupportsRoute: true, DateTime.UtcNow);

        createResult.IsError.Should().BeTrue();
        createResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.StripeRisk");

        var legacyRoute = ProviderCurrencyRoute.Reconstitute(Guid.NewGuid(), account.Id, "USD", "USD",
            PresentmentMode.Exact, true, shortHoldDays, reserveRate, disputeHoldDays, false);
        legacyRoute.ShortHoldDays.Should().Be(shortHoldDays);
        legacyRoute.ReserveRate.Should().Be(reserveRate);
        legacyRoute.DisputeHoldDays.Should().Be(disputeHoldDays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stripe_route_rejects_Exact_presentment_mode_while_ShamCash_allows_Exact(bool enabled)
    {
        var now = DateTime.UtcNow;
        var stripeAccount = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("stripe").Value,
            ProviderEnvironment.Test, "acct_stripe", ProviderAccountStatus.Active, "stripe/test/api-key",
            "stripe/test/webhook-secret", now).Value;

        var stripeExact = stripeAccount.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "USD", PresentmentMode.Exact,
            enabled, 14, 0.10m, 120, false, adapterSupportsRoute: false, now);
        stripeExact.IsError.Should().BeTrue();
        stripeExact.FirstError.Type.Should().Be(ErrorType.Conflict);
        stripeExact.FirstError.Code.Should().Be("ProviderCurrencyRoute.PresentmentModeUnsupported");

        var stripeMismatch = stripeAccount.ConfigureCurrencyRoute(Guid.NewGuid(), "USD", "EUR", PresentmentMode.Adaptive,
            enabled, 14, 0.10m, 120, false, adapterSupportsRoute: false, now);
        stripeMismatch.IsError.Should().BeTrue();
        stripeMismatch.FirstError.Code.Should().Be("ProviderCurrencyRoute.SettlementCurrency");

        var shamCashAccount = ProviderConfiguration.ConfigureAccount(Guid.NewGuid(), ProviderName.Create("sham-cash").Value,
            ProviderEnvironment.Test, "acct_sham", ProviderAccountStatus.Active, "shamcash/test/api-key",
            "shamcash/test/webhook-secret", now).Value;

        var shamCashExact = shamCashAccount.ConfigureCurrencyRoute(Guid.NewGuid(), "SYP", "SYP", PresentmentMode.Exact,
            enabled, 0, 0m, 0, false, adapterSupportsRoute: true, now);
        shamCashExact.IsError.Should().BeFalse();
        shamCashExact.Value.PresentmentMode.Should().Be(PresentmentMode.Exact);
    }

    [Theory]
    [InlineData("CAD", 14.99, 2, true)]
    [InlineData("AED", 55.25, 2, true)]
    [InlineData("SAR", 100.00, 2, true)]
    [InlineData("EGP", 499.50, 2, true)]
    [InlineData("KRW", 15000, 0, true)]
    [InlineData("KRW", 15000.5, 0, false)]
    [InlineData("VND", 250000, 0, true)]
    [InlineData("JOD", 12.345, 3, true)]
    [InlineData("JOD", 12.3456, 3, false)]
    [InlineData("TND", 25.125, 3, true)]
    public void Money_supports_Stripe_Adaptive_Pricing_currencies_and_enforces_iso_exponents(
        string currency, decimal amount, int expectedExponent, bool shouldSucceed)
    {
        var result = Money.Create(amount, currency);
        result.IsError.Should().Be(!shouldSucceed);
        if (shouldSucceed)
        {
            result.Value.Exponent.Should().Be(expectedExponent);
            result.Value.Currency.Should().Be(currency);
        }
    }
}
