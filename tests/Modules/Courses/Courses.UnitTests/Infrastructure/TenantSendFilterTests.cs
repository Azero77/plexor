using AlphaZero.Shared.Infrastructure.Messaging;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure;

public class TenantSendFilterTests
{
    public sealed record SampleSentCommand(Guid Id);

    public sealed class ObservedTenantCapture
    {
        public Guid? CapturedTenantId { get; set; }
    }

    public sealed class SampleSentCommandConsumer(
        IAmbientTenantContext ambient,
        ObservedTenantCapture capture) : IConsumer<SampleSentCommand>
    {
        public Task Consume(ConsumeContext<SampleSentCommand> context)
        {
            capture.CapturedTenantId = ambient.TenantId;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SendFilter_Should_StampTenantHeader_And_RestoreAmbientTenantOnConsume()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAmbientTenantContext, AmbientTenantContext>();
        services.AddSingleton<ObservedTenantCapture>();
        services.AddMassTransitTestHarness(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();
            x.AddConsumer<SampleSentCommandConsumer>();
            x.UsingInMemory((context, cfg) =>
            {
                cfg.UseConsumeFilter(typeof(TenantConsumeFilter<>), context);
                cfg.UsePublishFilter(typeof(TenantPublishFilter<>), context);
                cfg.UseSendFilter(typeof(TenantSendFilter<>), context);
                cfg.ConfigureEndpoints(context);
            });
        });

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        var tenantId = Guid.NewGuid();
        var ambient = provider.GetRequiredService<IAmbientTenantContext>();
        var capture = provider.GetRequiredService<ObservedTenantCapture>();

        using (ambient.Push(tenantId))
        {
            var endpoint = await harness.Bus.GetSendEndpoint(new Uri("queue:sample-sent-command"));
            await endpoint.Send(new SampleSentCommand(Guid.NewGuid()));
        }

        (await harness.GetConsumerHarness<SampleSentCommandConsumer>().Consumed.Any<SampleSentCommand>()).Should().BeTrue();
        capture.CapturedTenantId.Should().Be(tenantId);
    }
}
