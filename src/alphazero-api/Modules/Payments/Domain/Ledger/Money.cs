using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Ledger;

public sealed record Money
{
    private static readonly IReadOnlyDictionary<string, int> CurrencyExponents = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        // 0-decimal ISO 4217 currencies (including Stripe zero-decimal & ISK)
        ["BIF"] = 0, ["CLP"] = 0, ["DJF"] = 0, ["GNF"] = 0, ["ISK"] = 0,
        ["JPY"] = 0, ["KMF"] = 0, ["KRW"] = 0, ["MGA"] = 0, ["PYG"] = 0,
        ["RWF"] = 0, ["UGX"] = 0, ["VND"] = 0, ["VUV"] = 0, ["XAF"] = 0,
        ["XOF"] = 0, ["XPF"] = 0,

        // 3-decimal ISO 4217 currencies
        ["BHD"] = 3, ["IQD"] = 3, ["JOD"] = 3, ["KWD"] = 3, ["LYD"] = 3,
        ["OMR"] = 3, ["TND"] = 3,

        // 2-decimal ISO 4217 currencies (Stripe Adaptive Pricing & ShamCash)
        ["AED"] = 2, ["AFN"] = 2, ["ALL"] = 2, ["AMD"] = 2, ["ANG"] = 2,
        ["AOA"] = 2, ["ARS"] = 2, ["AUD"] = 2, ["AWG"] = 2, ["AZN"] = 2,
        ["BAM"] = 2, ["BBD"] = 2, ["BDT"] = 2, ["BGN"] = 2, ["BMD"] = 2,
        ["BND"] = 2, ["BOB"] = 2, ["BRL"] = 2, ["BSD"] = 2, ["BWP"] = 2,
        ["BYN"] = 2, ["BZD"] = 2, ["CAD"] = 2, ["CDF"] = 2, ["CHF"] = 2,
        ["CNY"] = 2, ["COP"] = 2, ["CRC"] = 2, ["CVE"] = 2, ["CZK"] = 2,
        ["DKK"] = 2, ["DOP"] = 2, ["DZD"] = 2, ["EGP"] = 2, ["ETB"] = 2,
        ["EUR"] = 2, ["FJD"] = 2, ["FKP"] = 2, ["GBP"] = 2, ["GEL"] = 2,
        ["GIP"] = 2, ["GMD"] = 2, ["GTQ"] = 2, ["GYD"] = 2, ["HKD"] = 2,
        ["HNL"] = 2, ["HTG"] = 2, ["HUF"] = 2, ["IDR"] = 2, ["ILS"] = 2,
        ["INR"] = 2, ["JMD"] = 2, ["KES"] = 2, ["KGS"] = 2, ["KHR"] = 2,
        ["KYD"] = 2, ["KZT"] = 2, ["LAK"] = 2, ["LBP"] = 2, ["LKR"] = 2,
        ["LRD"] = 2, ["LSL"] = 2, ["MAD"] = 2, ["MDL"] = 2, ["MKD"] = 2,
        ["MMK"] = 2, ["MNT"] = 2, ["MOP"] = 2, ["MUR"] = 2, ["MVR"] = 2,
        ["MWK"] = 2, ["MXN"] = 2, ["MYR"] = 2, ["MZN"] = 2, ["NAD"] = 2,
        ["NGN"] = 2, ["NIO"] = 2, ["NOK"] = 2, ["NPR"] = 2, ["NZD"] = 2,
        ["PAB"] = 2, ["PEN"] = 2, ["PGK"] = 2, ["PHP"] = 2, ["PKR"] = 2,
        ["PLN"] = 2, ["QAR"] = 2, ["RON"] = 2, ["RSD"] = 2, ["RUB"] = 2,
        ["SAR"] = 2, ["SBD"] = 2, ["SCR"] = 2, ["SEK"] = 2, ["SGD"] = 2,
        ["SHP"] = 2, ["SLE"] = 2, ["SOS"] = 2, ["SRD"] = 2, ["STD"] = 2,
        ["SYP"] = 2, ["SZL"] = 2, ["THB"] = 2, ["TJS"] = 2, ["TOP"] = 2,
        ["TRY"] = 2, ["TTD"] = 2, ["TWD"] = 2, ["TZS"] = 2, ["UAH"] = 2,
        ["USD"] = 2, ["UYU"] = 2, ["UZS"] = 2, ["WST"] = 2, ["XCD"] = 2,
        ["XCG"] = 2, ["YER"] = 2, ["ZAR"] = 2, ["ZMW"] = 2
    };

    public static IReadOnlyDictionary<string, int> SupportedCurrencies => CurrencyExponents;

    public static bool TryGetExponent(string currency, out int exponent) =>
        CurrencyExponents.TryGetValue(currency, out exponent);

    private Money(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }
    public string Currency { get; }
    public int Exponent => CurrencyExponents[Currency];

    public static ErrorOr<Money> Create(decimal amount, string currency, bool allowZero = false)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Length != 3 || currency != currency.ToUpperInvariant()
            || !CurrencyExponents.TryGetValue(currency, out var exponent))
            return Error.Validation("Money.Currency", "Currency must be a supported ISO 4217 code.");
        if (allowZero ? amount < 0 : amount <= 0)
            return Error.Validation("Money.Amount", allowZero ? "Amount cannot be negative." : "Amount must be positive.");

        var scale = exponent switch { 0 => 1m, 2 => 100m, 3 => 1000m, _ => throw new InvalidOperationException() };
        if (decimal.Truncate(amount * scale) != amount * scale)
            return Error.Validation("Money.MinorUnits", $"{currency} amount must use at most {exponent} decimal places.");

        return new Money(amount, currency);
    }

    public static decimal Round(decimal amount, string currency)
    {
        if (!CurrencyExponents.TryGetValue(currency, out var exponent))
            throw new ArgumentException("Unsupported currency.", nameof(currency));
        return decimal.Round(amount, exponent, MidpointRounding.AwayFromZero);
    }
}
