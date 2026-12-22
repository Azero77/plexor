using ErrorOr;

namespace AlphaZero.Shared.Application;

public sealed record DbConstraintError(
    string SqlState,
    string? ConstraintName,
    string? MessageText);

public interface IDbConstraintErrorMapper
{
    Error? Map(DbConstraintError constraintError);
}
