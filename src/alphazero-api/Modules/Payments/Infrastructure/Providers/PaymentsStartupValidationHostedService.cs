using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Providers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers;

public sealed class PaymentsStartupValidationHostedService(
    IPaymentsModule paymentsModule,
    ILogger<PaymentsStartupValidationHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var result = await paymentsModule.Send(new ValidateEnabledPaymentProviders(), cancellationToken);
        if (result.IsError)
        {
            var message = string.Join("; ", result.Errors.Select(error => error.Description));
            logger.LogCritical("Payments startup validation failed: {Message}", message);
            throw new InvalidOperationException(message);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
