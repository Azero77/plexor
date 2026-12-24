using AlphaZero.Modules.Payments.Domain.Settlements;

namespace AlphaZero.Modules.Payments.Application.Settlements;

public sealed class SettlementOptions
{
    public const string SectionName = "Payments:Settlement";

    public int DailyReconciliationStalenessHours { get; set; } = SettlementPolicy.DefaultDailyReconciliationStalenessHours;

    public TimeSpan GetStalenessThreshold() =>
        TimeSpan.FromHours(DailyReconciliationStalenessHours > 0
            ? DailyReconciliationStalenessHours
            : SettlementPolicy.DefaultDailyReconciliationStalenessHours);
}
