using AlphaZero.Shared.Infrastructure.Tenats;
using MassTransit;

namespace AlphaZero.Shared.Infrastructure.Messaging;

/// <summary>
/// Stamps the ambient tenant onto outgoing <c>Send</c> envelopes (such as saga commands)
/// so consumers running off <see cref="ConsumeContext{T}"/> restore it via <see cref="TenantConsumeFilter{T}"/>.
/// </summary>
public sealed class TenantSendFilter<T> : IFilter<SendContext<T>>
    where T : class
{
    private readonly IAmbientTenantContext _ambient;

    public TenantSendFilter(IAmbientTenantContext ambient) => _ambient = ambient;

    public async Task Send(SendContext<T> context, IPipe<SendContext<T>> next)
    {
        TenantPublishFilter<T>.StampTenantHeader(context, _ambient);
        await next.Send(context);
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("tenant");
}
