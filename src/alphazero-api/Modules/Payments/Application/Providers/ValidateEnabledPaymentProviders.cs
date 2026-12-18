using AlphaZero.Modules.Payments.Application.Settings;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Providers;

public sealed record ValidateEnabledPaymentProviders : IRequest<ErrorOr<Success>>;

public sealed class ValidateEnabledPaymentProvidersHandler(
    IPaymentConfigurationRepository repository,
    IProviderCapabilityRegistry capabilities)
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

        return Result.Success;
    }
}
