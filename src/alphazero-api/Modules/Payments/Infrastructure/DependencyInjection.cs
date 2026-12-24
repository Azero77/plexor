using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Infrastructure.Analytics;
using AlphaZero.Modules.Payments.Infrastructure.Behaviors;
using AlphaZero.Modules.Payments.Infrastructure.CrossModule;
using AlphaZero.Modules.Payments.Infrastructure.Ledger;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using AlphaZero.Modules.Payments.Infrastructure.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Webhooks;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Payments.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPaymentsGlobalInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        DatabaseSettings dbSettings = DatabaseSettings.GetDatabaseSettings(configuration);

        services.AddDbContext<AppDbContext>((sp, opts) =>
        {
            opts.UseNpgsql(dbSettings.ConnectionString, h =>
            {
                h.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                h.MigrationsHistoryTable("__PaymentsMigrationHistory", AppDbContext.Schema);
            });
        });
        services.AddHostedService<PaymentsStartupValidationHostedService>();
        services.AddHostedService<WebhookSweeperWorker>();
        var webhookArchiveOptions = new WebhookArchiveOptions();
        configuration.GetSection(WebhookArchiveOptions.SectionName).Bind(webhookArchiveOptions);
        services.TryAddSingleton(webhookArchiveOptions);
        services.AddHostedService<WebhookArchiveWorker>();
        services.TryAddSingleton<ShamCashSyncWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ShamCashSyncWorker>());
        services.TryAddSingleton<IClock, Clock>();
        services.TryAddSingleton<IPaymentSecretResolver, PaymentSecretResolver>();

        var shamCashOptions = new ShamCashOptions();
        configuration.GetSection(ShamCashOptions.SectionName).Bind(shamCashOptions);
        services.TryAddSingleton(shamCashOptions);
        services.TryAddSingleton(sp =>
        {
            var hostEnvironment = sp.GetService<IHostEnvironment>();
            var checkoutOptions = new CheckoutEnvironmentOptions
            {
                AllowTestProviders = hostEnvironment is null || !hostEnvironment.IsProduction()
            };
            var section = configuration.GetSection(CheckoutEnvironmentOptions.SectionName);
            if (section.Exists())
                section.Bind(checkoutOptions);
            return checkoutOptions;
        });
        services.TryAddSingleton<ShamCashRateLimitCoordinator>();
        services.AddShamCashResilientHttpClient(shamCashOptions);
        services.TryAddScoped<ShamCashApiClient>();
        services.TryAddScoped<IShamCashSessionLookup, ShamCashSessionLookup>();
        services.AddScoped<ICheckoutProvider, ShamCashCheckoutProvider>();
        services.TryAddScoped<ShamCashEventNormalizer>();
        services.AddScoped<IProviderEventNormalizer>(sp => sp.GetRequiredService<ShamCashEventNormalizer>());
        services.TryAddScoped<ShamCashReconciler>();
        services.AddScoped<IProviderReconciler>(sp => sp.GetRequiredService<ShamCashReconciler>());
        services.AddScoped<IProviderSyncRunner>(sp => sp.GetRequiredService<ShamCashReconciler>());

        var stripeOptions = new StripeOptions();
        configuration.GetSection(StripeOptions.SectionName).Bind(stripeOptions);
        services.TryAddSingleton(stripeOptions);
        services.AddHttpClient(StripeClientFactory.HttpClientName);
        services.TryAddSingleton<IStripeClientFactory, StripeClientFactory>();
        services.TryAddScoped<IStripeWebhookLookup, StripeWebhookLookup>();
        services.AddSingleton<IProviderStartupValidator, StripeStartupValidator>();
        services.AddScoped<ICheckoutProvider, StripeCheckoutProvider>();
        services.AddScoped<IRefundProvider, StripeRefundProvider>();
        services.TryAddScoped<StripeEventNormalizer>();
        services.AddScoped<IProviderEventNormalizer>(sp => sp.GetRequiredService<StripeEventNormalizer>());
        services.TryAddScoped<StripeReconciler>();
        services.AddScoped<IProviderReconciler>(sp => sp.GetRequiredService<StripeReconciler>());
        services.TryAddSingleton<StripeSyncWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<StripeSyncWorker>());

        var schedulerOptions = new ReconciliationSchedulerOptions();
        configuration.GetSection(ReconciliationSchedulerOptions.SectionName).Bind(schedulerOptions);
        services.TryAddSingleton(schedulerOptions);
        services.TryAddSingleton<ReconciliationSchedulerWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ReconciliationSchedulerWorker>());

        var analyticsOptions = new AnalyticsOptions();
        configuration.GetSection(AnalyticsOptions.SectionName).Bind(analyticsOptions);
        services.TryAddSingleton(analyticsOptions);
        services.TryAddSingleton<ProductDailyPurchasesRefreshWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<ProductDailyPurchasesRefreshWorker>());

        services.AddHealthChecks()
            .AddCheck<Observability.PaymentsHealthCheck>("payments", tags: ["ready", "payments"]);

        return services;
    }

    public static IServiceCollection AddPaymentsPrivateInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IUnitOfWork, UnitOfWork<AppDbContext>>();
        services.AddSingleton<IDbConstraintErrorMapper, PaymentsDbConstraintErrorMapper>();
        services.AddScoped<ICatalogProductRepository, CatalogProductRepository>();
        services.AddScoped<IPriceRepository, CatalogPriceRepository>();
        services.AddScoped<IPaymentConfigurationRepository, PaymentConfigurationRepository>();
        services.AddScoped<IAcademyRiskOverrideRepository, AcademyRiskOverrideRepository>();
        services.AddScoped<IPurchaseCaptureRepository, PurchaseCaptureRepository>();
        services.AddScoped<IFinanceReviewStore, FinanceReviewStore>();
        services.AddScoped<IAftercareStore, AftercareStore>();
        services.AddScoped<ILedgerWriter, LedgerWriter>();
        services.AddScoped<CheckoutRepository>();
        services.AddScoped<ICheckoutRepository>(sp => sp.GetRequiredService<CheckoutRepository>());
        services.AddScoped<ICheckoutSessionLifecycleRepository>(sp => sp.GetRequiredService<CheckoutRepository>());
        services.AddScoped<IPayableEligibilityChecker, PayableEligibilityChecker>();
        services.AddScoped<ICourseCatalogSnapshotProvider, CourseCatalogSnapshotProvider>();
        services.AddScoped<IPaymentsReadStore, PaymentsReadStore>();
        services.AddScoped<IWebhookStore, WebhookStore>();
        services.AddScoped<IWebhookArchiveStore, WebhookArchiveStore>();
        services.AddScoped<IWebhookArchiveStorage, S3WebhookArchiveStorage>();
        services.AddScoped<IWebhookArchiveReader, WebhookArchiveReader>();
        services.AddScoped<IReconciliationStore, ReconciliationStore>();
        services.AddScoped<ISettlementStore, SettlementStore>();
        services.AddScoped<IAnalyticsStore, AnalyticsStore>();
        services.AddScoped<INonProviderReconciliationStore, NonProviderReconciliationStore>();
        services.AddScoped<IProviderCapabilityRegistry, ProviderCapabilityRegistry>();

        var settlementOptions = new SettlementOptions();
        configuration.GetSection(SettlementOptions.SectionName).Bind(settlementOptions);
        services.TryAddSingleton(settlementOptions);

        // Register MediatR handlers and validators from the Application assembly
        var applicationAssembly = typeof(Application.IPaymentsModule).Assembly;

        services.AddValidatorsFromAssembly(applicationAssembly);

        services.AddMediatR(opts =>
        {
            opts.RegisterServicesFromAssembly(applicationAssembly);
            opts.AddOpenBehavior(typeof(ValidationBehavior<,>));
            opts.AddOpenBehavior(typeof(TransactionalBehavior<,>));
            opts.AddOpenBehavior(typeof(UnitOfWorkDecoratorCommandHandler<,>));
        });

        return services;
    }
}
