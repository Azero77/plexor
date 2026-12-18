using ErrorOr;

namespace AlphaZero.Modules.Payments.Application.Providers;

public interface IPaymentSecretResolver
{
    Task<ErrorOr<string>> ResolveAsync(
        string secretName,
        bool bypassCache = false,
        CancellationToken cancellationToken = default);
}
