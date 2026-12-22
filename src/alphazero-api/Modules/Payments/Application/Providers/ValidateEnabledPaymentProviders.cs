using AlphaZero.Modules.Payments.Application.Settings;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Providers;

public interface IProviderStartupValidator
{
    string ProviderName { get; }
    Task<ErrorOr<Success>> ValidateAsync(CancellationToken cancellationToken);
}

public sealed record ValidateEnabledPaymentProviders : IRequest<ErrorOr<Success>>;

public sealed class ValidateEnabledPaymentProvidersHandler(
    IPaymentConfigurationRepository repository,
    IProviderCapabilityRegistry capabilities,
    IEnumerable<IProviderStartupValidator>? validators = null)
    : IRequestHandler<ValidateEnabledPaymentProviders, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ValidateEnabledPaymentProviders request, CancellationToken cancellationToken)
    {
        var enabledProviders = await repository.GetEnabledProviderNamesAsync(cancellationToken);
        var unadapted = enabledProviders
            .Where(name => !capabilities.IsProviderRegistered(name))
            .ToArray();

        if (unadapted.Length > 0)
        {
            return Error.Conflict(
                "Payments.StartupValidationFailed",
                $"Enabled payment provider(s) lack a registered capability adapter: {string.Join(", ", unadapted)}.");
        }

        if (validators is not null)
        {
            var enabledSet = new HashSet<string>(enabledProviders, StringComparer.OrdinalIgnoreCase);
            foreach (var validator in validators.Where(v => enabledSet.Contains(v.ProviderName)))
            {
                var validation = await validator.ValidateAsync(cancellationToken);
                if (validation.IsError)
                    return validation.Errors;
            }
        }

        return Result.Success;
    }
}
