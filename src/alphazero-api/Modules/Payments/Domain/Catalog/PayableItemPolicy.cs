using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Catalog;

public enum PayableOwnershipMode
{
    SingleOwnership,
    Repeatable
}

public static class PayableItemPolicy
{
    public const string CoursePlanItemType = "CoursePlan";

    private static readonly Dictionary<string, PayableOwnershipMode> KnownItemTypes =
        new(StringComparer.Ordinal)
        {
            [CoursePlanItemType] = PayableOwnershipMode.SingleOwnership
        };

    public static ErrorOr<PayableOwnershipMode> ResolveOwnershipMode(string itemType)
    {
        if (!string.IsNullOrWhiteSpace(itemType) && KnownItemTypes.TryGetValue(itemType.Trim(), out var mode))
            return mode;

        return Error.Conflict(
            "Checkout.UnsupportedItemType",
            $"Payable item type '{itemType}' is not registered with an ownership policy.");
    }
}
