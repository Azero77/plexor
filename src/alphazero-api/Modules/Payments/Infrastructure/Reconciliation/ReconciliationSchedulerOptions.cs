namespace AlphaZero.Modules.Payments.Infrastructure.Reconciliation;

public sealed class ReconciliationSchedulerOptions
{
    public const string SectionName = "Payments:ReconciliationScheduler";

    /// <summary>Dark-safe default: disabled until explicitly enabled via configuration.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Loop tick interval used to evaluate which per-kind checks are due.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan LedgerInternalInterval { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan MirrorVsCoursesInterval { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan StaleSessionsInterval { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan UnappliedReceiptsInterval { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan NegativePayablesInterval { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan StaleSessionSla { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan StaleSessionMissingExternalIdGrace { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan UnappliedAgingThreshold { get; set; } = TimeSpan.FromHours(48);
}
