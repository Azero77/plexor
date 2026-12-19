using Stripe;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal interface IStripeClientFactory
{
    IStripeClient Create(string apiKey);
}

internal sealed class StripeClientFactory(
    IHttpClientFactory httpClientFactory,
    StripeOptions options) : IStripeClientFactory
{
    public const string HttpClientName = "Stripe";

    public IStripeClient Create(string apiKey)
    {
        var httpClient = httpClientFactory.CreateClient(HttpClientName);
        var stripeHttp = new SystemNetHttpClient(
            httpClient,
            maxNetworkRetries: Math.Max(0, options.MaxNetworkRetries));
        return new StripeClient(apiKey, httpClient: stripeHttp);
    }
}
