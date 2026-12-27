using AlphaZero.Modules.Library.Domain;

namespace AlphaZero.Modules.Library.Application.AccessCodes.Queries;

/// <summary>
/// Read-only projection of an access code.
/// Invariant: contains ZERO plaintext or hashed secret fields (never exposes RawCode or CodeHash).
/// </summary>
public record AccessCodeSummaryDto(
    Guid Id,
    Guid? BatchId,
    Guid? LibraryId,
    string TargetResourceArn,
    string Status,
    decimal FaceValue,
    string Currency,
    DateTime? SoldAt,
    DateTime? RedeemedAt,
    DateTime? VoidedAt);

public record BatchStatusDto(
    Guid BatchId,
    Guid? LibraryId,
    string TargetResourceArn,
    int TotalCodes,
    int Minted,
    int Distributed,
    int Sold,
    int Redeemed,
    int Voided,
    int Expired,
    DateTime CreatedAt);

public static class AccessCodeStatusParser
{
    public static bool TryParse(string? value, out AccessCodeStatus? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        if (Enum.TryParse<AccessCodeStatus>(value.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            status = parsed;
            return true;
        }

        return false;
    }
}
