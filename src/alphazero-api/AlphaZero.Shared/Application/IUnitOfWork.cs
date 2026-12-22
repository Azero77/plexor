using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Shared.Application;

public interface IUnitOfWork
{
    void TrackEntity(params AggregateRoot[] entities);
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
    Task<ErrorOr<int>> SaveChangesOrErrorAsync(CancellationToken cancellationToken);
}
