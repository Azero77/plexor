using AlphaZero.Modules.Payments.Domain.Ledger;
using ErrorOr;
using Stripe;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal static class StripeMoneyConverter
{
    public static ErrorOr<long> ToMinorUnits(decimal majorAmount, string currency)
    {
        var normalized = NormalizeCurrency(currency);
        if (!Money.TryGetExponent(normalized, out var exponent))
            return Error.Validation("Money.Currency", $"Unsupported currency '{currency}'.");

        var scale = ScaleForExponent(exponent);
        return checked((long)decimal.Round(majorAmount * scale, 0, MidpointRounding.AwayFromZero));
    }

    public static ErrorOr<decimal> FromMinorUnits(long minorUnits, string currency)
    {
        var normalized = NormalizeCurrency(currency);
        if (!Money.TryGetExponent(normalized, out var exponent))
            return Error.Validation("Money.Currency", $"Unsupported currency '{currency}'.");

        var scale = ScaleForExponent(exponent);
        return minorUnits / scale;
    }

    public static decimal? ComputeFxRate(
        decimal presentmentMajor,
        string presentmentCurrency,
        decimal settlementMajor,
        string settlementCurrency)
    {
        if (string.Equals(presentmentCurrency, settlementCurrency, StringComparison.OrdinalIgnoreCase))
            return null;

        if (settlementMajor <= 0m)
            return null;

        return decimal.Round(presentmentMajor / settlementMajor, 8, MidpointRounding.AwayFromZero);
    }

    public static string NormalizeCurrency(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? string.Empty : currency.Trim().ToUpperInvariant();

    public static bool IsDefinitiveClientError(StripeException exception)
    {
        var status = (int?)exception.HttpStatusCode;
        return status is >= 400 and < 500 and not 408 and not 429;
    }

    public static bool IsAuthError(StripeException exception)
    {
        var status = (int?)exception.HttpStatusCode;
        return status is 401 or 403;
    }

    private static decimal ScaleForExponent(int exponent) => exponent switch
    {
        0 => 1m,
        2 => 100m,
        3 => 1000m,
        _ => throw new InvalidOperationException($"Unsupported currency exponent {exponent}.")
    };
}
