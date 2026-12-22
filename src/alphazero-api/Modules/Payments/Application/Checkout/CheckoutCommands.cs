using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Checkout;

public interface ICheckoutRepository
{
    Task<Product?> GetProductAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken);
    Task<Price?> GetActivePriceAsync(Guid tenantId, Guid productId, Guid priceId, CancellationToken cancellationToken);
    Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProviderConfiguration>> GetProviderConfigurationsAsync(CancellationToken cancellationToken);
    Task<CheckoutSession?> GetPendingSessionAsync(Guid userId, Guid productId, CancellationToken cancellationToken);
    Task AddSessionAsync(CheckoutSession session, CancellationToken cancellationToken);
    Task UpdateSessionAsync(CheckoutSession session, CancellationToken cancellationToken);
}

public interface IPayableEligibilityChecker
{
    Task<ErrorOr<bool>> HasActiveEntitlementAsync(Guid tenantId, Guid userId, string itemType,
        string targetResourceArn, CancellationToken cancellationToken);
}

public sealed class CheckoutEnvironmentOptions
{
    public const string SectionName = "Payments:Checkout";
    public bool AllowTestProviders { get; set; } = true;
}

public sealed record HostedCheckoutRequest(
    Guid ProviderAccountId,
    string ProviderName,
    ProviderEnvironment Environment,
    string ExternalAccountId,
    string CredentialSecretName,
    Guid ProviderCurrencyRouteId,
    Guid CheckoutSessionId,
    Money LockedPrice,
    string IntegrationCurrency,
    string SettlementCurrency,
    PresentmentMode PresentmentMode,
    string ProductTitle,
    string? ExistingExternalCheckoutId = null,
    Guid? TenantId = null,
    Guid? UserId = null,
    Guid? ProductId = null,
    Guid? PriceId = null);

public sealed record ProviderCheckoutMetadata(
    string? PaymentNote = null,
    string? ReceiverAddress = null,
    string? ReceiverName = null);

public sealed record HostedCheckoutResult(
    string ExternalCheckoutId,
    string HostedUrl,
    DateTime? ExpiresAt,
    ProviderCheckoutMetadata Metadata,
    bool IsExpiredAtProvider = false);

public interface ICheckoutProvider
{
    string ProviderName { get; }
    bool SupportsCurrencyRoute(string integrationCurrency, string settlementCurrency, PresentmentMode presentmentMode);

    /// <summary>CheckoutSessionId is the deterministic provider idempotency root.</summary>
    Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(HostedCheckoutRequest request,
        CancellationToken cancellationToken);

    /// <summary>Validates that the connected provider account supports settling in the given currency.</summary>
    Task<ErrorOr<Success>> ValidateAccountSettlementCurrencyAsync(
        ProviderEnvironment environment,
        string externalAccountId,
        string credentialSecretName,
        string settlementCurrency,
        CancellationToken cancellationToken) =>
        Task.FromResult<ErrorOr<Success>>(Result.Success);
}

public sealed record PaymentMethodDto(
    Guid ProviderCurrencyRouteId,
    string ProviderName,
    string IntegrationCurrency,
    string SettlementCurrency,
    string PresentmentMode);

public sealed record CheckoutSessionDto(
    Guid Id,
    Guid TenantId,
    Guid UserId,
    Guid ProductId,
    Guid PriceId,
    Guid ProviderCurrencyRouteId,
    string Status,
    string? ExternalCheckoutId,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    DateTime? ExpiredAt);

public sealed record CreateCheckoutSessionResult(CheckoutSessionDto Session, HostedCheckoutResult Hosted);

public sealed record CreateCheckoutSession(Guid TenantId, Guid UserId, Guid ProductId, Guid PriceId,
    Guid ProviderCurrencyRouteId) : ICommand<CreateCheckoutSessionResult>;

public sealed record CheckoutEligibilityResult(IReadOnlyList<PaymentMethodDto> Methods, bool HasActiveEntitlement);

public sealed record GetAvailableCheckoutMethods(Guid TenantId, Guid UserId, Guid ProductId, Guid PriceId)
    : IQuery<CheckoutEligibilityResult>;

public sealed class GetAvailableCheckoutMethodsHandler(
    ICheckoutRepository repository,
    IPayableEligibilityChecker eligibilityChecker,
    CheckoutEnvironmentOptions? environmentOptions = null)
    : IRequestHandler<GetAvailableCheckoutMethods, ErrorOr<CheckoutEligibilityResult>>
{
    public async Task<ErrorOr<CheckoutEligibilityResult>> Handle(GetAvailableCheckoutMethods request,
        CancellationToken cancellationToken)
    {
        var product = await repository.GetProductAsync(request.TenantId, request.ProductId, cancellationToken);
        if (product is null) return Error.NotFound("Product.NotFound", "Product was not found.");
        var price = await repository.GetActivePriceAsync(request.TenantId, request.ProductId, request.PriceId,
            cancellationToken);
        if (price is null)
            return Error.Conflict("Checkout.PriceUnavailable", "An active compatible Price is required.");

        var ownershipMode = PayableItemPolicy.ResolveOwnershipMode(product.ItemType);
        if (ownershipMode.IsError) return ownershipMode.Errors;

        var hasActiveEntitlement = false;
        if (ownershipMode.Value == PayableOwnershipMode.SingleOwnership)
        {
            var entitlement = await eligibilityChecker.HasActiveEntitlementAsync(
                request.TenantId, request.UserId, product.ItemType, product.TargetResourceArn, cancellationToken);
            if (entitlement.IsError) return entitlement.Errors;
            hasActiveEntitlement = entitlement.Value;
        }

        var allowTestProviders = environmentOptions?.AllowTestProviders ?? true;
        var methods = CheckoutEligibilityPolicy.Decide(product, price,
            await repository.GetSettingsAsync(request.TenantId, cancellationToken),
            await repository.GetProviderConfigurationsAsync(cancellationToken), hasActiveEntitlement,
            allowTestProviders);
        if (methods.IsError) return methods.Errors;

        var methodDtos = methods.Value
            .Select(m => new PaymentMethodDto(
                m.ProviderCurrencyRouteId,
                m.ProviderName,
                m.IntegrationCurrency,
                m.SettlementCurrency,
                m.PresentmentMode.ToString()))
            .ToArray();
        return new CheckoutEligibilityResult(methodDtos, hasActiveEntitlement);
    }
}

/// <summary>Public provider orchestrator. The durable intent phase commits before provider I/O.</summary>
public sealed class CreateCheckoutSessionHandler(ISender sender, IProviderCapabilityRegistry capabilities)
    : IRequestHandler<CreateCheckoutSession, ErrorOr<CreateCheckoutSessionResult>>
{
    public async Task<ErrorOr<CreateCheckoutSessionResult>> Handle(CreateCheckoutSession request,
        CancellationToken cancellationToken)
    {
        var eligibility = await sender.Send(new GetAvailableCheckoutMethods(request.TenantId, request.UserId,
            request.ProductId, request.PriceId), cancellationToken);
        if (eligibility.IsError) return eligibility.Errors;

        var selectedMethod = eligibility.Value.Methods
            .FirstOrDefault(method => method.ProviderCurrencyRouteId == request.ProviderCurrencyRouteId);
        if (selectedMethod is null)
            return Error.Conflict("Checkout.RouteUnavailable", "Selected route is not an eligible Payment Method.");

        var providerName = ProviderName.Create(selectedMethod.ProviderName);
        if (providerName.IsError) return providerName.Errors;
        if (!Enum.TryParse<PresentmentMode>(selectedMethod.PresentmentMode, out var presentmentMode))
            return Error.Conflict("Checkout.RouteUnavailable", "Selected route has an unsupported presentment mode.");

        var checkoutProvider = capabilities.ResolveCheckoutProvider(providerName.Value);
        if (checkoutProvider.IsError) return checkoutProvider.Errors;
        if (!capabilities.SupportsCurrencyRoute(providerName.Value, selectedMethod.IntegrationCurrency,
                selectedMethod.SettlementCurrency, presentmentMode))
            return Error.Conflict("Checkout.CapabilityUnavailable",
                "Selected route is not supported by the registered provider capability.");

        var intent = await sender.Send(new CreateCheckoutIntent(request.TenantId, request.UserId,
            request.ProductId, request.PriceId, request.ProviderCurrencyRouteId, eligibility.Value.Methods), cancellationToken);
        if (intent.IsError) return intent.Errors;

        var external = await checkoutProvider.Value.CreateHostedCheckoutAsync(
            ToHostedRequest(intent.Value), cancellationToken);
        if (external.IsError)
        {
            if (intent.Value.Session.ExternalCheckoutId is null && IsDefinitiveContractRejection(external.Errors))
                await sender.Send(new ExpireCheckoutSession(intent.Value.Session.Id), cancellationToken);
            return external.Errors; // Ambiguous outcomes retain the committed Pending intent.
        }

        CheckoutIntent activeIntent = intent.Value;
        HostedCheckoutResult activeHosted = external.Value;
        if (activeHosted.IsExpiredAtProvider)
        {
            var expired = await sender.Send(new ExpireCheckoutSession(activeIntent.Session.Id), cancellationToken);
            if (expired.IsError) return expired.Errors;

            var refreshedIntent = await sender.Send(new CreateCheckoutIntent(request.TenantId, request.UserId,
                request.ProductId, request.PriceId, request.ProviderCurrencyRouteId, eligibility.Value.Methods), cancellationToken);
            if (refreshedIntent.IsError) return refreshedIntent.Errors;

            var refreshedExternal = await checkoutProvider.Value.CreateHostedCheckoutAsync(
                ToHostedRequest(refreshedIntent.Value), cancellationToken);
            if (refreshedExternal.IsError)
            {
                if (refreshedIntent.Value.Session.ExternalCheckoutId is null && IsDefinitiveContractRejection(refreshedExternal.Errors))
                    await sender.Send(new ExpireCheckoutSession(refreshedIntent.Value.Session.Id), cancellationToken);
                return refreshedExternal.Errors;
            }
            if (refreshedExternal.Value.IsExpiredAtProvider)
                return Error.Conflict("Checkout.ProviderSessionExpired",
                    "Fresh provider checkout session was reported expired.");

            activeIntent = refreshedIntent.Value;
            activeHosted = refreshedExternal.Value;
        }

        var stamped = await sender.Send(
            new StampProviderCheckoutSession(activeIntent.Session.Id, activeHosted.ExternalCheckoutId),
            cancellationToken);
        if (stamped.IsError) return stamped.Errors;

        var s = stamped.Value;
        var sessionDto = new CheckoutSessionDto(
            s.Id,
            s.TenantId,
            s.UserId,
            s.ProductId,
            s.PriceId,
            s.ProviderCurrencyRouteId,
            s.Status.ToString(),
            s.ExternalCheckoutId,
            s.CreatedAt,
            s.CompletedAt,
            s.ExpiredAt);
        return new CreateCheckoutSessionResult(sessionDto, activeHosted);
    }

    private static bool IsDefinitiveContractRejection(IReadOnlyList<Error> errors) =>
        errors.Any(error => error.Code.StartsWith("Checkout.ProviderContract.", StringComparison.Ordinal));

    private static HostedCheckoutRequest ToHostedRequest(CheckoutIntent intent) => new(
        intent.ProviderAccountId,
        intent.ProviderName,
        intent.Environment,
        intent.ExternalAccountId,
        intent.CredentialSecretName,
        intent.Session.ProviderCurrencyRouteId,
        intent.Session.Id,
        intent.LockedPrice,
        intent.IntegrationCurrency,
        intent.SettlementCurrency,
        intent.PresentmentMode,
        intent.ProductTitle,
        intent.Session.ExternalCheckoutId,
        intent.Session.TenantId,
        intent.Session.UserId,
        intent.Session.ProductId,
        intent.Session.PriceId);
}

public sealed record CheckoutIntent(
    CheckoutSession Session,
    Money LockedPrice,
    Guid ProviderAccountId,
    string ProviderName,
    ProviderEnvironment Environment,
    string ExternalAccountId,
    string CredentialSecretName,
    string IntegrationCurrency,
    string SettlementCurrency,
    PresentmentMode PresentmentMode,
    string ProductTitle);

/// <summary>Internal transactional phase; origins must call CreateCheckoutSession instead.</summary>
public sealed record CreateCheckoutIntent(Guid TenantId, Guid UserId, Guid ProductId, Guid PriceId,
    Guid ProviderCurrencyRouteId, IReadOnlyList<PaymentMethodDto> EligibleMethods)
    : ICommand<CheckoutIntent>, ITransactionalCommand;

public sealed class CreateCheckoutIntentHandler(ICheckoutRepository repository, IClock clock)
    : IRequestHandler<CreateCheckoutIntent, ErrorOr<CheckoutIntent>>
{
    public async Task<ErrorOr<CheckoutIntent>> Handle(CreateCheckoutIntent request, CancellationToken cancellationToken)
    {
        var product = await repository.GetProductAsync(request.TenantId, request.ProductId, cancellationToken);
        if (product is null) return Error.NotFound("Product.NotFound", "Product was not found.");
        var price = await repository.GetActivePriceAsync(request.TenantId, request.ProductId, request.PriceId, cancellationToken);
        if (price is null) return Error.Conflict("Checkout.PriceUnavailable", "An active compatible Price is required.");
        if (!request.EligibleMethods.Any(method => method.ProviderCurrencyRouteId == request.ProviderCurrencyRouteId))
            return Error.Conflict("Checkout.RouteUnavailable", "Selected route is not an eligible Payment Method.");

        var providers = await repository.GetProviderConfigurationsAsync(cancellationToken);
        var accountRoute = providers
            .SelectMany(account => account.Routes.Select(route => new { Account = account, Route = route }))
            .SingleOrDefault(candidate => candidate.Route.Id == request.ProviderCurrencyRouteId);
        if (accountRoute is null || !accountRoute.Route.IsEnabled || accountRoute.Account.Status != ProviderAccountStatus.Active)
            return Error.Conflict("Checkout.RouteUnavailable", "Selected route is not an eligible Payment Method.");

        var pending = await repository.GetPendingSessionAsync(request.UserId, request.ProductId, cancellationToken);
        if (pending is not null)
        {
            if (pending.TenantId != request.TenantId || pending.PriceId != request.PriceId
                || pending.ProviderCurrencyRouteId != request.ProviderCurrencyRouteId)
                return Error.Conflict("Checkout.PendingIntent", "An existing Pending Checkout Session has locked a different Price or route.");
            return new CheckoutIntent(
                pending,
                price.Amount,
                accountRoute.Account.Id,
                accountRoute.Account.Provider.Value,
                accountRoute.Account.Environment,
                accountRoute.Account.ExternalAccountId,
                accountRoute.Account.CredentialSecretName,
                accountRoute.Route.IntegrationCurrency,
                accountRoute.Route.SettlementCurrency,
                accountRoute.Route.PresentmentMode,
                product.Title);
        }

        var created = CheckoutSession.Create(Guid.NewGuid(), request.TenantId, request.UserId, request.ProductId,
            request.PriceId, request.ProviderCurrencyRouteId, clock.Now);
        if (created.IsError) return created.Errors;
        await repository.AddSessionAsync(created.Value, cancellationToken);
        return new CheckoutIntent(
            created.Value,
            price.Amount,
            accountRoute.Account.Id,
            accountRoute.Account.Provider.Value,
            accountRoute.Account.Environment,
            accountRoute.Account.ExternalAccountId,
            accountRoute.Account.CredentialSecretName,
            accountRoute.Route.IntegrationCurrency,
            accountRoute.Route.SettlementCurrency,
            accountRoute.Route.PresentmentMode,
            product.Title);
    }
}

/// <summary>Internal idempotent result phase, committed independently after provider I/O.</summary>
public sealed record StampProviderCheckoutSession(Guid SessionId, string ExternalCheckoutId)
    : ICommand<CheckoutSession>, ITransactionalCommand;

public sealed class StampProviderCheckoutSessionHandler(ICheckoutSessionLifecycleRepository repository)
    : IRequestHandler<StampProviderCheckoutSession, ErrorOr<CheckoutSession>>
{
    public async Task<ErrorOr<CheckoutSession>> Handle(StampProviderCheckoutSession request, CancellationToken cancellationToken)
    {
        var session = await repository.GetSessionAsync(request.SessionId, cancellationToken);
        if (session is null) return Error.NotFound("CheckoutSession.NotFound", "Checkout Session was not found.");
        var stamped = session.StampProviderSession(request.ExternalCheckoutId);
        if (stamped.IsError) return stamped.Errors;
        await repository.UpdateAsync(session, cancellationToken);
        return session;
    }
}

public sealed record ExpireCheckoutSession(Guid SessionId) : ICommand<Success>, ITransactionalCommand;

public interface ICheckoutSessionLifecycleRepository
{
    Task<CheckoutSession?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task UpdateAsync(CheckoutSession session, CancellationToken cancellationToken);
}

public sealed class ExpireCheckoutSessionHandler(ICheckoutSessionLifecycleRepository repository, IClock clock)
    : IRequestHandler<ExpireCheckoutSession, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ExpireCheckoutSession request, CancellationToken cancellationToken)
    {
        var session = await repository.GetSessionAsync(request.SessionId, cancellationToken);
        if (session is null) return Error.NotFound("CheckoutSession.NotFound", "Checkout Session was not found.");
        var expired = session.Expire(clock.Now);
        if (expired.IsError) return expired.Errors;
        await repository.UpdateAsync(session, cancellationToken);
        return Result.Success;
    }
}
