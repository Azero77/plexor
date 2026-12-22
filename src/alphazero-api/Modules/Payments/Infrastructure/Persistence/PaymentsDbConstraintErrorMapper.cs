using AlphaZero.Shared.Application;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class PaymentsDbConstraintErrorMapper : IDbConstraintErrorMapper
{
    private const string ProviderRouteIdentityImmutableMessage = "Provider currency route identity is immutable";
    private const string ObjectNotInPrerequisiteStateSqlState = "55000";

    private static readonly IReadOnlyDictionary<string, Error> ConstraintErrors =
        new Dictionary<string, Error>(StringComparer.Ordinal)
        {
            ["UQ_ProviderAccounts_Identity"] = Error.Conflict(
                "ProviderAccount.AlreadyExists",
                "A provider account with the same provider, environment, and external account ID already exists."),
            ["UQ_ProviderCurrencyRoutes_Account_IntegrationCurrency"] = Error.Conflict(
                "ProviderCurrencyRoute.AlreadyExists",
                "A provider currency route for this integration currency already exists on this provider account."),
            ["TR_ProviderCurrencyRoutes_Identity"] = Error.Conflict(
                "ProviderCurrencyRoute.IdentityImmutable",
                "Provider currency route identity (integration currency, settlement currency, and presentment mode) is immutable."),
            ["UQ_Settlements_ProviderTransactionId"] = Error.Conflict(
                "Settlement.ProviderTransactionAlreadyLinked",
                "Outgoing Provider Transaction is already linked to another Settlement."),
            ["UQ_Settlements_Source_ExternalReference"] = Error.Conflict(
                "Settlement.DuplicateExternalReference",
                "A Settlement with the same source account and external reference already exists."),
            ["UQ_PaymentReviewCases_InFlightSettlement"] = Error.Conflict(
                "Settlement.InFlightCaseExists",
                "An open or approved Settlement review case already exists for this AcademyPayable account.")
        };

    public Error? Map(DbConstraintError constraintError)
    {
        if (!string.IsNullOrEmpty(constraintError.ConstraintName)
            && ConstraintErrors.TryGetValue(constraintError.ConstraintName, out var byConstraint))
        {
            return byConstraint;
        }

        // PostgreSQL BEFORE UPDATE triggers raising ERRCODE '55000' leave ConstraintName null.
        if (string.Equals(constraintError.SqlState, ObjectNotInPrerequisiteStateSqlState, StringComparison.Ordinal)
            && string.Equals(constraintError.MessageText, ProviderRouteIdentityImmutableMessage, StringComparison.Ordinal))
        {
            return ConstraintErrors["TR_ProviderCurrencyRoutes_Identity"];
        }

        return null;
    }
}
