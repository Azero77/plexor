using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Catalog;

public interface IPriceRepository
{
    Task<Price?> FindForArchiveAsync(Guid priceId, CancellationToken cancellationToken);
    Task<bool> ProductExistsAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken);
    Task<bool> HasActivePriceAsync(Guid productId, string currency, CancellationToken cancellationToken);
    Task<bool> HasActiveCheckoutAsync(Guid priceId, CancellationToken cancellationToken);
    Task AddAsync(Price price, CancellationToken cancellationToken);
    Task UpdateAsync(Price price, CancellationToken cancellationToken);
}

public sealed record PriceDto(
    Guid PriceId,
    Guid TenantId,
    Guid ProductId,
    decimal Amount,
    string Currency,
    bool IsActive,
    DateTime CreatedAt);

public sealed record CreatePrice(Guid TenantId, Guid ProductId, decimal Amount, string Currency, Guid CreatedByUserId)
    : ICommand<PriceDto>, ITransactionalCommand;

public sealed class CreatePriceHandler(IPriceRepository prices, IClock clock)
    : IRequestHandler<CreatePrice, ErrorOr<PriceDto>>
{
    public async Task<ErrorOr<PriceDto>> Handle(CreatePrice request, CancellationToken cancellationToken)
    {
        if (!await prices.ProductExistsAsync(request.TenantId, request.ProductId, cancellationToken))
            return Error.NotFound("Product.NotFound", "Product does not exist in this Academy.");
        var money = Money.Create(request.Amount, request.Currency);
        if (money.IsError) return money.Errors;
        if (await prices.HasActivePriceAsync(request.ProductId, request.Currency, cancellationToken))
            return Error.Conflict("Price.ActiveExists", "An active Price already exists for this Product and currency.");
        var price = Price.Create(Guid.NewGuid(), request.TenantId, request.ProductId, money.Value,
            request.CreatedByUserId, clock.Now);
        if (price.IsError) return price.Errors;
        await prices.AddAsync(price.Value, cancellationToken);
        var p = price.Value;
        return new PriceDto(p.Id, p.TenantId, p.ProductId, p.Amount.Amount, p.Amount.Currency, p.IsActive, p.CreatedAt);
    }
}

public sealed record ArchivePrice(Guid TenantId, Guid PriceId) : ICommand<Success>, ITransactionalCommand;

public sealed class ArchivePriceHandler(IPriceRepository prices, IClock clock)
    : IRequestHandler<ArchivePrice, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ArchivePrice request, CancellationToken cancellationToken)
    {
        var price = await prices.FindForArchiveAsync(request.PriceId, cancellationToken);
        if (price is null || price.TenantId != request.TenantId)
            return Error.NotFound("Price.NotFound", "Price was not found.");
        var result = price.Archive(clock.Now,
            await prices.HasActiveCheckoutAsync(price.Id, cancellationToken));
        if (result.IsError) return result.Errors;
        await prices.UpdateAsync(price, cancellationToken);
        return result;
    }
}
