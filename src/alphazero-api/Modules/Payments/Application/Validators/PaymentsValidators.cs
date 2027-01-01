using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Settlements;
using FluentValidation;

namespace AlphaZero.Modules.Payments.Application.Validators;

public sealed class OpenSettlementReviewValidator : AbstractValidator<OpenSettlementReview>
{
    public OpenSettlementReviewValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.PayableAccountId).NotEmpty();
        RuleFor(x => x.SourceAccountId).NotEmpty();
        RuleFor(x => x.DestinationSnapshot).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.OpenedByUserId).NotEmpty();
        RuleFor(x => x.EvidenceReference).NotEmpty().MaximumLength(512);
        RuleFor(x => x.ProviderSupportReference).MaximumLength(255).When(x => x.ProviderSupportReference is not null);
    }
}

public sealed class RevalidateSettlementIntentValidator : AbstractValidator<RevalidateSettlementIntent>
{
    public RevalidateSettlementIntentValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
    }
}

public sealed class RecordSettlementValidator : AbstractValidator<RecordSettlement>
{
    public RecordSettlementValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.RecordedByUserId).NotEmpty();
        RuleFor(x => x.ExternalReference).NotEmpty().MaximumLength(255);
        RuleFor(x => x.EvidenceReference).NotEmpty().MaximumLength(512);
        RuleFor(x => x.Notes).MaximumLength(512).When(x => x.Notes is not null);
    }
}

public sealed class CreatePriceValidator : AbstractValidator<CreatePrice>
{
    public CreatePriceValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.CreatedByUserId).NotEmpty();
    }
}

public sealed class ArchivePriceValidator : AbstractValidator<ArchivePrice>
{
    public ArchivePriceValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
    }
}

public sealed class UpdateAcademyPaymentSettingsValidator : AbstractValidator<UpdateAcademyPaymentSettings>
{
    public UpdateAcademyPaymentSettingsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.CommissionShare).InclusiveBetween(0m, 1m);
        RuleFor(x => x.RefundWindowDays).InclusiveBetween((short)0, (short)365).When(x => x.RefundWindowDays.HasValue);
        RuleFor(x => x.ActorUserId).NotEmpty();
    }
}

public sealed class UpsertAcademyProviderRiskOverrideValidator : AbstractValidator<UpsertAcademyProviderRiskOverride>
{
    public UpsertAcademyProviderRiskOverrideValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.RouteId).NotEmpty();
        RuleFor(x => x.ShortHoldDays).GreaterThanOrEqualTo((short)0).When(x => x.ShortHoldDays.HasValue);
        RuleFor(x => x.DisputeHoldDays).GreaterThanOrEqualTo((short)0).When(x => x.DisputeHoldDays.HasValue);
        RuleFor(x => x.ReserveRate).InclusiveBetween(0m, 1m).When(x => x.ReserveRate.HasValue);
        RuleFor(x => x.ActorUserId).NotEmpty();
    }
}

public sealed class ConfigureProviderAccountValidator : AbstractValidator<ConfigureProviderAccount>
{
    public ConfigureProviderAccountValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.ProviderName).NotEmpty().MaximumLength(32);
        RuleFor(x => x.ExternalAccountId).NotEmpty().MaximumLength(255);
        RuleFor(x => x.CredentialSecretName).NotEmpty().MaximumLength(255);
        RuleFor(x => x.WebhookSecretName).NotEmpty().MaximumLength(255);
    }
}

public sealed class SetProviderAccountStatusValidator : AbstractValidator<SetProviderAccountStatus>
{
    public SetProviderAccountStatusValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
    }
}

public sealed class UpdateProviderAccountValidator : AbstractValidator<UpdateProviderAccount>
{
    public UpdateProviderAccountValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.ExternalAccountId).MaximumLength(255).When(x => x.ExternalAccountId is not null);
        RuleFor(x => x.CredentialSecretName).MaximumLength(255).When(x => x.CredentialSecretName is not null);
        RuleFor(x => x.WebhookSecretName).MaximumLength(255).When(x => x.WebhookSecretName is not null);
    }
}

public sealed class ConfigureProviderCurrencyRouteValidator : AbstractValidator<ConfigureProviderCurrencyRoute>
{
    public ConfigureProviderCurrencyRouteValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.RouteId).NotEmpty();
        RuleFor(x => x.IntegrationCurrency).NotEmpty().Length(3);
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.ShortHoldDays).GreaterThanOrEqualTo((short)0);
        RuleFor(x => x.DisputeHoldDays).GreaterThanOrEqualTo((short)0);
        RuleFor(x => x.ReserveRate).InclusiveBetween(0m, 1m);
    }
}

public sealed class DisableProviderCurrencyRouteValidator : AbstractValidator<DisableProviderCurrencyRoute>
{
    public DisableProviderCurrencyRouteValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.RouteId).NotEmpty();
    }
}

public sealed class GetAvailableCheckoutMethodsValidator : AbstractValidator<GetAvailableCheckoutMethods>
{
    public GetAvailableCheckoutMethodsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
    }
}

public sealed class CreateCheckoutSessionValidator : AbstractValidator<CreateCheckoutSession>
{
    public CreateCheckoutSessionValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.PriceId).NotEmpty();
        RuleFor(x => x.ProviderCurrencyRouteId).NotEmpty();
    }
}

public sealed class OpenPaymentReviewValidator : AbstractValidator<OpenPaymentReview>
{
    public OpenPaymentReviewValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.OpenedByUserId).NotEmpty();
        RuleFor(x => x.EvidenceReference).NotEmpty().MaximumLength(512);
        RuleFor(x => x.ProviderSupportReference).MaximumLength(255).When(x => x.ProviderSupportReference is not null);
    }
}

public sealed class DecidePaymentReviewValidator : AbstractValidator<DecidePaymentReview>
{
    public DecidePaymentReviewValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.DecidedByUserId).NotEmpty();
        RuleFor(x => x.Notes).MaximumLength(1024).When(x => x.Notes is not null);
    }
}

public sealed class ApplyUnappliedFundsValidator : AbstractValidator<ApplyUnappliedFunds>
{
    public ApplyUnappliedFundsValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.ActorUserId).NotEmpty();
        RuleFor(x => x.Resolution).MaximumLength(1024).When(x => x.Resolution is not null);
    }
}

public sealed class ReturnUnappliedFundsValidator : AbstractValidator<ReturnUnappliedFunds>
{
    public ReturnUnappliedFundsValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.ExternalTransactionId).NotEmpty().MaximumLength(255);
        RuleFor(x => x.OccurredAt).NotEmpty();
        RuleFor(x => x.EvidenceReference).NotEmpty().MaximumLength(512);
        RuleFor(x => x.ActorUserId).NotEmpty();
        RuleFor(x => x.Resolution).MaximumLength(1024).When(x => x.Resolution is not null);
    }
}

public sealed class RunProviderReconciliationValidator : AbstractValidator<RunProviderReconciliation>
{
    public RunProviderReconciliationValidator()
    {
        RuleFor(x => x.TriggeredBy).NotEmpty().MaximumLength(64);
    }
}

public sealed class ResolveReconciliationFindingValidator : AbstractValidator<ResolveReconciliationFinding>
{
    public ResolveReconciliationFindingValidator()
    {
        RuleFor(x => x.FindingId).NotEmpty();
        RuleFor(x => x.ResolvedByUserId).NotEmpty();
    }
}

public sealed class ListReconciliationRunsValidator : AbstractValidator<ListReconciliationRuns>
{
    public ListReconciliationRunsValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100);
    }
}

public sealed class ListReconciliationFindingsValidator : AbstractValidator<ListReconciliationFindings>
{
    public ListReconciliationFindingsValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100);
    }
}

public sealed class RequestRefundValidator : AbstractValidator<RequestRefund>
{
    public RequestRefundValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.PurchaseId).NotEmpty();
        RuleFor(x => x.Reason).MaximumLength(512).When(x => x.Reason is not null);
    }
}

public sealed class CancelRefundRequestValidator : AbstractValidator<CancelRefundRequest>
{
    public CancelRefundRequestValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.RefundRequestId).NotEmpty();
    }
}

public sealed class ListStudentPurchaseRefundRequestsValidator : AbstractValidator<ListStudentPurchaseRefundRequests>
{
    public ListStudentPurchaseRefundRequestsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.PurchaseId).NotEmpty();
    }
}

public sealed class ListStudentRefundRequestsValidator : AbstractValidator<ListStudentRefundRequests>
{
    public ListStudentRefundRequestsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Limit).InclusiveBetween(1, 200);
    }
}

public sealed class ListPlatformRefundRequestsValidator : AbstractValidator<ListPlatformRefundRequests>
{
    public ListPlatformRefundRequestsValidator()
    {
        RuleFor(x => x.Limit).InclusiveBetween(1, 200);
    }
}

public sealed class DecideRefundRequestValidator : AbstractValidator<DecideRefundRequest>
{
    public DecideRefundRequestValidator()
    {
        RuleFor(x => x.RefundRequestId).NotEmpty();
        RuleFor(x => x.DecidedByUserId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0).When(x => x.Amount.HasValue);
        RuleFor(x => x.ReasonCode).MaximumLength(32).When(x => x.ReasonCode is not null);
        RuleFor(x => x.DecisionNotes).MaximumLength(1024).When(x => x.DecisionNotes is not null);
    }
}

public sealed class IssuePlatformRefundValidator : AbstractValidator<IssuePlatformRefund>
{
    public IssuePlatformRefundValidator()
    {
        RuleFor(x => x.PurchaseId).NotEmpty();
        RuleFor(x => x.IssuedByUserId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0).When(x => x.Amount.HasValue);
        RuleFor(x => x.ReasonCode).MaximumLength(32).When(x => x.ReasonCode is not null);
        RuleFor(x => x.Reason).MaximumLength(512).When(x => x.Reason is not null);
    }
}

public sealed class RetryRefundValidator : AbstractValidator<RetryRefund>
{
    public RetryRefundValidator()
    {
        RuleFor(x => x.RefundId).NotEmpty();
    }
}

public sealed class ReversePurchaseFromSupportValidator : AbstractValidator<ReversePurchaseFromSupport>
{
    public ReversePurchaseFromSupportValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.ExternalTransactionId).NotEmpty().MaximumLength(255);
        RuleFor(x => x.OccurredAt).NotEmpty();
        RuleFor(x => x.EvidenceReference).NotEmpty().MaximumLength(512);
        RuleFor(x => x.ActorUserId).NotEmpty();
        RuleFor(x => x.Resolution).MaximumLength(1024).When(x => x.Resolution is not null);
    }
}

public sealed class ResolveManualCorrectionValidator : AbstractValidator<ResolveManualCorrection>
{
    public ResolveManualCorrectionValidator()
    {
        RuleFor(x => x.CaseId).NotEmpty();
        RuleFor(x => x.ActorUserId).NotEmpty();
        RuleFor(x => x.Resolution).MaximumLength(1024).When(x => x.Resolution is not null);
    }
}

public sealed class RebuildProductDailyPurchasesValidator : AbstractValidator<RebuildProductDailyPurchases>
{
    public RebuildProductDailyPurchasesValidator()
    {
        RuleFor(x => x.FromDay)
            .LessThanOrEqualTo(x => x.ToDay!.Value)
            .When(x => x.FromDay.HasValue && x.ToDay.HasValue);
    }
}

public sealed class GetRevenueAnalyticsValidator : AbstractValidator<GetRevenueAnalytics>
{
    public GetRevenueAnalyticsValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.FromDay).LessThanOrEqualTo(x => x.ToDay);
    }
}

public sealed class ListAnalyticsTransactionsValidator : AbstractValidator<ListAnalyticsTransactions>
{
    public ListAnalyticsTransactionsValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.FromDay)
            .LessThanOrEqualTo(x => x.ToDay!.Value)
            .When(x => x.FromDay.HasValue && x.ToDay.HasValue);
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100);
    }
}

public sealed class GetAnalyticsTransactionDetailValidator : AbstractValidator<GetAnalyticsTransactionDetail>
{
    public GetAnalyticsTransactionDetailValidator()
    {
        RuleFor(x => x.PurchaseId).NotEmpty();
    }
}

public sealed class GetRefundRateAnalyticsValidator : AbstractValidator<GetRefundRateAnalytics>
{
    public GetRefundRateAnalyticsValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.FromDay).LessThanOrEqualTo(x => x.ToDay);
    }
}

public sealed class GetTopProductsAnalyticsValidator : AbstractValidator<GetTopProductsAnalytics>
{
    public GetTopProductsAnalyticsValidator()
    {
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
        RuleFor(x => x.FromDay).LessThanOrEqualTo(x => x.ToDay);
        RuleFor(x => x.Limit).InclusiveBetween(1, 100);
    }
}

public sealed class GetSettlementPositionAnalyticsValidator : AbstractValidator<GetSettlementPositionAnalytics>
{
    public GetSettlementPositionAnalyticsValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.ProviderAccountId).NotEmpty();
        RuleFor(x => x.SettlementCurrency).NotEmpty().Length(3);
    }
}
