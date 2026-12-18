using System.Net;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Payments.UnitTests.Infrastructure;

public sealed class PaymentSecretResolverTests
{
    [Fact]
    public async Task Development_resolves_from_configuration_and_fails_closed_when_missing_without_logging_secret()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Secrets:shamcash/test/api-key"] = "super-secret-dev-token",
                ["Payments:Secrets:shamcash/test/empty"] = "   "
            })
            .Build();
        var ssm = new StubSsmClient(_ => throw new InvalidOperationException("SSM should not be called in Development"));
        var logger = new CapturingLogger<PaymentSecretResolver>();
        var resolver = new PaymentSecretResolver(
            ssm,
            config,
            new StubHostEnvironment(Environments.Development),
            new StubClock(DateTime.UtcNow),
            logger);

        var ok = await resolver.ResolveAsync("shamcash/test/api-key");
        ok.IsError.Should().BeFalse();
        ok.Value.Should().Be("super-secret-dev-token");
        ssm.Calls.Should().BeEmpty();

        var empty = await resolver.ResolveAsync("shamcash/test/empty");
        empty.IsError.Should().BeTrue();
        empty.FirstError.Code.Should().Be("Payments.SecretUnavailable");

        var missing = await resolver.ResolveAsync("shamcash/test/missing");
        missing.IsError.Should().BeTrue();
        missing.FirstError.Code.Should().Be("Payments.SecretUnavailable");

        logger.Messages.Should().NotContain(msg => msg.Contains("super-secret-dev-token", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Testing")]
    [InlineData("Test")]
    public async Task Testing_environments_resolve_from_configuration_without_calling_ssm(string environmentName)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Secrets:shamcash/test/api-key"] = "test-env-secret"
            })
            .Build();
        var ssm = new StubSsmClient(_ => throw new InvalidOperationException("SSM should not be called in test environment"));
        var resolver = new PaymentSecretResolver(
            ssm,
            config,
            new StubHostEnvironment(environmentName),
            new StubClock(DateTime.UtcNow),
            new CapturingLogger<PaymentSecretResolver>());

        var result = await resolver.ResolveAsync("shamcash/test/api-key");

        result.IsError.Should().BeFalse();
        result.Value.Should().Be("test-env-secret");
        ssm.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Explicit_configuration_opt_in_resolves_from_configuration_even_in_staging_or_production()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:Secrets:UseConfiguration"] = "true",
                ["Payments:Secrets:shamcash/staging/api-key"] = "staging-config-secret"
            })
            .Build();
        var ssm = new StubSsmClient(_ => throw new InvalidOperationException("SSM should not be called when UseConfiguration=true"));
        var resolver = new PaymentSecretResolver(
            ssm,
            config,
            new StubHostEnvironment(Environments.Staging),
            new StubClock(DateTime.UtcNow),
            new CapturingLogger<PaymentSecretResolver>());

        var result = await resolver.ResolveAsync("shamcash/staging/api-key");

        result.IsError.Should().BeFalse();
        result.Value.Should().Be("staging-config-secret");
        ssm.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Production_resolves_from_ssm_with_decryption_caches_short_ttl_and_supports_bypass()
    {
        var clock = new StubClock(new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));
        var currentSecret = "ssm-secret-v1";
        var ssm = new StubSsmClient(req =>
        {
            req.WithDecryption.Should().BeTrue();
            return new GetParameterResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                Parameter = new Parameter { Name = req.Name, Value = currentSecret }
            };
        });
        var logger = new CapturingLogger<PaymentSecretResolver>();
        IPaymentSecretResolver resolver = new PaymentSecretResolver(
            ssm,
            new ConfigurationBuilder().Build(),
            new StubHostEnvironment(Environments.Production),
            clock,
            logger);

        // First call hits SSM
        var first = await resolver.ResolveAsync("/payments/shamcash/live/api-key");
        first.Value.Should().Be("ssm-secret-v1");
        ssm.Calls.Should().HaveCount(1);

        // Second call within TTL uses cache
        currentSecret = "ssm-secret-v2";
        var cached = await resolver.ResolveAsync("/payments/shamcash/live/api-key");
        cached.Value.Should().Be("ssm-secret-v1");
        ssm.Calls.Should().HaveCount(1);

        // Forced bypass refreshes from SSM
        var bypassed = await resolver.ResolveAsync("/payments/shamcash/live/api-key", bypassCache: true);
        bypassed.Value.Should().Be("ssm-secret-v2");
        ssm.Calls.Should().HaveCount(2);

        // Advancing past TTL expires cache
        currentSecret = "ssm-secret-v3";
        clock.Now = clock.Now.AddMinutes(10);
        var expired = await resolver.ResolveAsync("/payments/shamcash/live/api-key");
        expired.Value.Should().Be("ssm-secret-v3");
        ssm.Calls.Should().HaveCount(3);

        logger.Messages.Should().NotContain(msg =>
            msg.Contains("ssm-secret-v1", StringComparison.Ordinal) ||
            msg.Contains("ssm-secret-v2", StringComparison.Ordinal) ||
            msg.Contains("ssm-secret-v3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Production_fails_closed_when_ssm_parameter_is_missing()
    {
        var ssm = new StubSsmClient(_ => throw new ParameterNotFoundException("Not found"));
        var logger = new CapturingLogger<PaymentSecretResolver>();
        var resolver = new PaymentSecretResolver(
            ssm,
            new ConfigurationBuilder().Build(),
            new StubHostEnvironment(Environments.Production),
            new StubClock(DateTime.UtcNow),
            logger);

        var result = await resolver.ResolveAsync("/payments/missing");

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Payments.SecretUnavailable");
    }

    private sealed class StubClock(DateTime now) : IClock
    {
        public DateTime Now { get; set; } = now;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "AlphaZero.Tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class StubSsmClient(Func<GetParameterRequest, GetParameterResponse> handler)
        : AmazonSimpleSystemsManagementClient(new Amazon.Runtime.AnonymousAWSCredentials(), Amazon.RegionEndpoint.EUNorth1)
    {
        public List<GetParameterRequest> Calls { get; } = [];

        public override Task<GetParameterResponse> GetParameterAsync(GetParameterRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(request);
            return Task.FromResult(handler(request));
        }
    }
}
