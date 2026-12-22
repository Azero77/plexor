using AlphaZero.Modules.Payments.Application.Providers;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed class StripeStartupValidator(StripeOptions options) : IProviderStartupValidator
{
    public string ProviderName => "stripe";

    public Task<ErrorOr<Success>> ValidateAsync(CancellationToken cancellationToken) =>
        Task.FromResult(options.ValidateCheckoutUrls());
}
