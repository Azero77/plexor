using System.Reflection;
using System.Runtime.CompilerServices;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Infrastructure.CrossModule;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Modules.Payments.Presentation;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Hosting;
using NetArchTest.Rules;

namespace Payments.UnitTests.Architecture;

/// <summary>
/// design.md §10 &amp; issue #80 architectural isolation gates for Payments Slice 3.
/// </summary>
public class PaymentsArchitectureTests
{
    private static readonly Assembly DomainAssembly = typeof(Money).Assembly;
    private static readonly Assembly IntegrationEventsAssembly = typeof(PurchaseActivatedIntegrationEvent).Assembly;
    private static readonly Assembly ApplicationAssembly = typeof(IPaymentsModule).Assembly;
    private static readonly Assembly InfrastructureAssembly = typeof(PayableEligibilityChecker).Assembly;
    private static readonly Assembly PresentationAssembly = typeof(PaymentsModule).Assembly;

    private static readonly string[] InternalPhaseCommands =
    [
        "CreateCheckoutIntent",
        "StampProviderCheckoutSession",
        "ExpireCheckoutSession",
        "IngestVerifiedProviderWebhook",
        "ProcessWebhookBatch",
        "ApplyNormalizedProviderActions",
        "MarkWebhookOutcome",
        "PersistPurchaseCapture",
        "PersistApplyUnappliedFunds",
        "ApproveRefundRequestIntent",
        "RejectRefundRequest",
        "CreatePlatformRefundIntent",
        "EnsureRefundIntent",
        "StampRefundCallResult"
    ];

    private static readonly string[] DomainServices =
    [
        "CheckoutEligibilityPolicy",
        "RefundabilityPolicy",
        "UnappliedFundsPolicy",
        "LedgerPostingFactory",
        "ShamCashHealthEvaluator"
    ];

    [Fact]
    public void Presentation_endpoints_and_consumers_must_not_reference_Infrastructure_persistence_or_provider_adapters()
    {
        var nonModuleTypes = Types.InAssembly(PresentationAssembly)
            .That()
            .DoNotHaveName(nameof(PaymentsModule))
            .And()
            .DoNotHaveNameStartingWith("<");

        var persistenceResult = nonModuleTypes
            .ShouldNot()
            .HaveDependencyOn("AlphaZero.Modules.Payments.Infrastructure.Persistence")
            .GetResult();

        persistenceResult.IsSuccessful.Should().BeTrue(
            $"Presentation endpoints/consumers must not reference Infrastructure.Persistence directly. Failing types: {FormatFailingTypes(persistenceResult)}");

        var providersResult = nonModuleTypes
            .ShouldNot()
            .HaveDependencyOn("AlphaZero.Modules.Payments.Infrastructure.Providers")
            .GetResult();

        providersResult.IsSuccessful.Should().BeTrue(
            $"Presentation endpoints/consumers must not reference Infrastructure.Providers directly. Failing types: {FormatFailingTypes(providersResult)}");

        var ledgerResult = nonModuleTypes
            .ShouldNot()
            .HaveDependencyOn("AlphaZero.Modules.Payments.Infrastructure.Ledger")
            .GetResult();

        ledgerResult.IsSuccessful.Should().BeTrue(
            $"Presentation endpoints/consumers must not reference Infrastructure.Ledger directly. Failing types: {FormatFailingTypes(ledgerResult)}");

        var consumerTypes = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ImplementInterface(typeof(IConsumer<>))
            .Or()
            .HaveNameEndingWith("Consumer");

        foreach (var forbiddenNs in new[]
        {
            "AlphaZero.Modules.Payments.Infrastructure.Persistence",
            "AlphaZero.Modules.Payments.Infrastructure.Providers",
            "AlphaZero.Modules.Payments.Infrastructure.Ledger"
        })
        {
            var consumerResult = consumerTypes
                .ShouldNot()
                .HaveDependencyOn(forbiddenNs)
                .GetResult();

            consumerResult.IsSuccessful.Should().BeTrue(
                $"Payments consumers must not reference {forbiddenNs} directly. Failing types: {FormatFailingTypes(consumerResult)}");
        }
    }

    [Fact]
    public void AWS_S3_SDK_must_not_escape_Payments_Infrastructure()
    {
        var nonInfrastructureAssemblies = new[]
        {
            DomainAssembly,
            IntegrationEventsAssembly,
            ApplicationAssembly,
            PresentationAssembly
        };

        foreach (var assembly in nonInfrastructureAssemblies)
        {
            var awsAssemblyViolations = assembly.GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .Where(name => name.StartsWith("AWSSDK.S3", StringComparison.OrdinalIgnoreCase))
                .ToList();

            awsAssemblyViolations.Should().BeEmpty(
                $"AWSSDK.S3 must be referenced only in Payments.Infrastructure; {assembly.GetName().Name} references {string.Join(", ", awsAssemblyViolations)}");

            var awsDepResult = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("Amazon.S3")
                .GetResult();

            awsDepResult.IsSuccessful.Should().BeTrue(
                $"Amazon.S3 types must stay inside Payments.Infrastructure; {assembly.GetName().Name} leaked: {FormatFailingTypes(awsDepResult)}");
        }
    }

    [Fact]
    public void Provider_DTOs_must_not_escape_Payments_Infrastructure()
    {
        var nonInfrastructureAssemblies = new[]
        {
            DomainAssembly,
            IntegrationEventsAssembly,
            ApplicationAssembly,
            PresentationAssembly
        };

        foreach (var assembly in nonInfrastructureAssemblies)
        {
            var stripeAssemblyViolations = assembly.GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .Where(name => name.StartsWith("Stripe", StringComparison.OrdinalIgnoreCase))
                .ToList();

            stripeAssemblyViolations.Should().BeEmpty(
                $"Stripe.net must be referenced only in Payments.Infrastructure; {assembly.GetName().Name} references {string.Join(", ", stripeAssemblyViolations)}");

            var stripeDepResult = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("Stripe")
                .GetResult();

            stripeDepResult.IsSuccessful.Should().BeTrue(
                $"Stripe.* types must stay inside Payments.Infrastructure; {assembly.GetName().Name} leaked: {FormatFailingTypes(stripeDepResult)}");

            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("AlphaZero.Modules.Payments.Infrastructure.Providers")
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                $"Provider DTOs/adapters must stay inside Payments.Infrastructure; {assembly.GetName().Name} leaked: {FormatFailingTypes(result)}");

            var dataModelResult = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities")
                .GetResult();

            dataModelResult.IsSuccessful.Should().BeTrue(
                $"EF DataModel types must stay inside Payments.Infrastructure; {assembly.GetName().Name} leaked: {FormatFailingTypes(dataModelResult)}");

            var wireDtoLeaks = assembly.GetTypes()
                .SelectMany(t => GetReferencedTypes(t))
                .Where(t => t.FullName is not null &&
                            (t.FullName.Contains("WireDto", StringComparison.Ordinal) ||
                             t.FullName.Contains("ShamCashWire", StringComparison.Ordinal) ||
                             t.Namespace?.StartsWith("AlphaZero.Modules.Payments.Infrastructure.Providers", StringComparison.Ordinal) == true ||
                             t.Namespace?.StartsWith("AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities", StringComparison.Ordinal) == true))
                .Select(t => t.FullName!)
                .Distinct()
                .ToList();

            wireDtoLeaks.Should().BeEmpty(
                $"{assembly.GetName().Name} must not expose provider wire DTOs or EF DataModels");
        }
    }

    [Fact]
    public void Origins_must_not_invoke_internal_phase_commands_or_Domain_services_directly()
    {
        var forbiddenTypes = InternalPhaseCommands
            .Select(name => ApplicationAssembly.GetTypes().FirstOrDefault(t => t.Name == name))
            .Concat(DomainServices.Select(name => DomainAssembly.GetTypes().FirstOrDefault(t => t.Name == name)))
            .Where(t => t is not null)
            .Select(t => t!.FullName!)
            .ToArray();

        forbiddenTypes.Should().NotBeEmpty();

        // 1. Presentation origins (all non-PaymentsModule types)
        var presentationOriginResult = Types.InAssembly(PresentationAssembly)
            .That()
            .DoNotHaveName(nameof(PaymentsModule))
            .ShouldNot()
            .HaveDependencyOnAny(forbiddenTypes)
            .GetResult();

        presentationOriginResult.IsSuccessful.Should().BeTrue(
            $"Presentation endpoints/consumers must not invoke internal phase commands or Domain services directly. Failing: {FormatFailingTypes(presentationOriginResult)}");

        // 2. Infrastructure workers and consumers
        var workerAndConsumerResult = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ImplementInterface(typeof(IHostedService))
            .Or()
            .ImplementInterface(typeof(IConsumer<>))
            .Or()
            .HaveNameEndingWith("Worker")
            .Or()
            .HaveNameEndingWith("Consumer")
            .ShouldNot()
            .HaveDependencyOnAny(forbiddenTypes)
            .GetResult();

        workerAndConsumerResult.IsSuccessful.Should().BeTrue(
            $"Workers and consumers must not invoke internal phase commands or Domain services directly. Failing: {FormatFailingTypes(workerAndConsumerResult)}");

        // 3. Infrastructure adapters, stores, and ledger writers must not inject MediatR or call internal phase commands
        var adapterAndStoreTypes = Types.InAssembly(InfrastructureAssembly)
            .That()
            .ResideInNamespaceStartingWith("AlphaZero.Modules.Payments.Infrastructure.Providers")
            .Or()
            .ResideInNamespaceStartingWith("AlphaZero.Modules.Payments.Infrastructure.Persistence")
            .Or()
            .ResideInNamespaceStartingWith("AlphaZero.Modules.Payments.Infrastructure.Ledger")
            .And()
            .DoNotHaveNameEndingWith("Worker");

        var mediatrInInfraResult = adapterAndStoreTypes
            .ShouldNot()
            .HaveDependencyOn("MediatR")
            .GetResult();

        mediatrInInfraResult.IsSuccessful.Should().BeTrue(
            $"Infrastructure adapters, stores, and ledger writers must not inject ISender/IMediator. Failing: {FormatFailingTypes(mediatrInInfraResult)}");

        var internalPhaseNames = InternalPhaseCommands
            .Select(name => ApplicationAssembly.GetTypes().FirstOrDefault(t => t.Name == name))
            .Where(t => t is not null)
            .Select(t => t!.FullName!)
            .ToArray();

        var internalPhaseInInfraResult = adapterAndStoreTypes
            .ShouldNot()
            .HaveDependencyOnAny(internalPhaseNames)
            .GetResult();

        internalPhaseInInfraResult.IsSuccessful.Should().BeTrue(
            $"Infrastructure adapters, stores, and ledger writers must not reference internal phase commands. Failing: {FormatFailingTypes(internalPhaseInInfraResult)}");

        var financialPolicies = new[]
        {
            "CheckoutEligibilityPolicy",
            "RefundabilityPolicy",
            "UnappliedFundsPolicy",
            "LedgerPostingFactory"
        }
        .Select(name => DomainAssembly.GetTypes().FirstOrDefault(t => t.Name == name))
        .Where(t => t is not null)
        .Select(t => t!.FullName!)
        .ToArray();

        var policyInInfraResult = adapterAndStoreTypes
            .ShouldNot()
            .HaveDependencyOnAny(financialPolicies)
            .GetResult();

        policyInInfraResult.IsSuccessful.Should().BeTrue(
            $"Infrastructure adapters, stores, and ledger writers must not call financial Domain policies directly. Failing: {FormatFailingTypes(policyInInfraResult)}");
    }

    [Fact]
    public void Payments_Presentation_must_not_depend_on_Payments_Domain()
    {
        var presentationTypes = Types.InAssembly(PresentationAssembly)
            .That()
            .DoNotHaveNameStartingWith("<");

        var domainDependencyResult = presentationTypes
            .ShouldNot()
            .HaveDependencyOn("AlphaZero.Modules.Payments.Domain")
            .GetResult();

        domainDependencyResult.IsSuccessful.Should().BeTrue(
            $"Payments.Presentation must not reference Payments.Domain directly; use Application DTOs instead. Failing: {FormatFailingTypes(domainDependencyResult)}");
    }

    [Fact]
    public void Payments_Domain_must_not_import_EF_MediatR_MassTransit_or_HTTP_SDKs()
    {
        var forbiddenAssemblyPrefixes = new[]
        {
            "Microsoft.EntityFrameworkCore",
            "MediatR",
            "MassTransit",
            "System.Net.Http",
            "AWSSDK",
            "Stripe",
            "FastEndpoints",
            "AlphaZero.Modules.Payments.Application",
            "AlphaZero.Modules.Payments.Infrastructure",
            "AlphaZero.Modules.Payments.Presentation",
            "AlphaZero.Modules.Payments.IntegrationEvents"
        };

        var directAssemblyViolations = DomainAssembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            // Compiler emits a metadata reference to MediatR.Contracts because Shared's IDomainEvent inherits INotification.
            .Where(name => !string.Equals(name, "MediatR.Contracts", StringComparison.OrdinalIgnoreCase))
            .Where(name => forbiddenAssemblyPrefixes.Any(prefix =>
                name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        directAssemblyViolations.Should().BeEmpty(
            "Payments.Domain must remain pure with zero direct references to EF Core, MediatR, MassTransit, HTTP, or provider SDKs");

        var typeViolations = new List<string>();
        foreach (var type in DomainAssembly.GetTypes())
        {
            // Transitive MediatR.INotification via AlphaZero.Shared.Domain.IDomainEvent is tolerated.
            var referenced = GetReferencedTypes(type, includeInterfaces: false);
            foreach (var dep in referenced)
            {
                var ns = dep.Namespace ?? string.Empty;
                if (forbiddenAssemblyPrefixes.Any(prefix =>
                        ns.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    typeViolations.Add($"{type.FullName} -> {dep.FullName}");
                }
            }

            foreach (var iface in type.GetInterfaces())
            {
                if (iface.FullName == "MediatR.INotification" && typeof(IDomainEvent).IsAssignableFrom(type))
                    continue;

                var ns = iface.Namespace ?? string.Empty;
                if (forbiddenAssemblyPrefixes.Any(prefix =>
                        ns.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    typeViolations.Add($"{type.FullName} implements {iface.FullName}");
                }
            }
        }

        typeViolations.Should().BeEmpty(
            "Payments.Domain types must not import EF Core, MediatR (beyond transitive IDomainEvent), MassTransit, or HTTP/provider SDKs");
    }

    [Fact]
    public void Payments_money_DataModels_must_not_implement_ISoftDeletable()
    {
        var dataModelTypes = InfrastructureAssembly.GetTypes()
            .Where(t => t.Namespace == "AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities")
            .ToList();

        dataModelTypes.Should().NotBeEmpty("EF DataModels must be present in Generated.Entities");

        var softDeleteImplementations = dataModelTypes
            .Where(t => typeof(ISoftDeletable).IsAssignableFrom(t) ||
                        t.GetProperty("IsDeleted") is not null ||
                        t.GetProperty("OnDeleted") is not null)
            .Select(t => t.FullName!)
            .ToList();

        softDeleteImplementations.Should().BeEmpty(
            "Financial/money DataModels in Payments must never implement ISoftDeletable or soft-delete columns");
    }

    [Fact]
    public void Payments_money_query_paths_must_require_explicit_scope_parameters()
    {
        var allowedScopeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "tenantId",
            "providerAccountId",
            "currency",
            "purchaseId",
            "caseId",
            "runId",
            "findingId",
            "incomingMovementId",
            "movementId",
            "reviewCaseId",
            "refundId",
            "refundRequestId",
            "externalRefundId",
            "disputeId",
            "externalDisputeId",
            "sessionId",
            "routeId",
            "priceId",
            "productId",
            "eventId"
        };

        // 1. Application IQuery<> types touching money/reconciliation/finance state
        var queryTypes = ApplicationAssembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface &&
                        t.GetInterfaces().Any(i =>
                            i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IQuery<>)))
            .Where(t => t.Name is not ("ListPaymentProviders" or "ListProviderDirectory" or "ListWebhookEvents" or "ListActiveShamCashSyncTargets" or "ListActiveStripeSyncTargets")) // configuration catalogs & platform webhook metadata (no money/payload join)
            .ToList();

        var unscopedQueries = new List<string>();
        foreach (var queryType in queryTypes)
        {
            var props = queryType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name);
            if (!props.Any(p => allowedScopeNames.Contains(p)))
                unscopedQueries.Add(queryType.FullName!);
        }

        unscopedQueries.Should().BeEmpty(
            "Every Application query over Payments money/tenant tables must declare an explicit scope property");

        // 2. Read/query store interfaces
        var storeInterfaces = new[]
        {
            typeof(IPaymentsReadStore),
            typeof(IReconciliationStore),
            typeof(IFinanceReviewStore),
            typeof(IAftercareStore)
        };

        var unscopedStoreMethods = new List<string>();
        foreach (var storeInterface in storeInterfaces)
        {
            foreach (var method in storeInterface.GetMethods())
            {
                if (!method.Name.StartsWith("List", StringComparison.Ordinal) &&
                    !method.Name.StartsWith("Get", StringComparison.Ordinal) &&
                    !method.Name.StartsWith("Find", StringComparison.Ordinal))
                {
                    continue;
                }

                // Non-money metadata catalogs / platform webhook event metadata (no payload blob)
                if (method.Name is "ListPaymentProvidersAsync" or "ListProviderDirectoryAsync" or "ListWebhookEventsAsync" or "ListActiveOrDegradedAccountsAsync")
                    continue;

                var paramNames = method.GetParameters().Select(p => p.Name ?? string.Empty);
                if (!paramNames.Any(p => allowedScopeNames.Contains(p)))
                    unscopedStoreMethods.Add($"{storeInterface.Name}.{method.Name}");
            }
        }

        unscopedStoreMethods.Should().BeEmpty(
            "Every Payments read/store query method over money tables must accept an explicit tenant/provider/currency/aggregate scope parameter");
    }

    private static string FormatFailingTypes(TestResult result) =>
        result.FailingTypeNames is { Count: > 0 }
            ? string.Join(", ", result.FailingTypeNames)
            : "(none)";

    private static IEnumerable<Type> GetReferencedTypes(Type type, bool includeInterfaces = true)
    {
        if (type.BaseType is not null)
            yield return type.BaseType;

        if (includeInterfaces)
        {
            foreach (var iface in type.GetInterfaces())
                yield return iface;
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                   BindingFlags.Instance | BindingFlags.Static |
                                   BindingFlags.DeclaredOnly;

        foreach (var field in type.GetFields(flags))
        {
            if (field.GetCustomAttribute<CompilerGeneratedAttribute>() is not null)
                continue;
            yield return field.FieldType;
        }

        foreach (var prop in type.GetProperties(flags))
            yield return prop.PropertyType;

        foreach (var method in type.GetMethods(flags))
        {
            yield return method.ReturnType;
            foreach (var param in method.GetParameters())
                yield return param.ParameterType;
        }
    }
}
