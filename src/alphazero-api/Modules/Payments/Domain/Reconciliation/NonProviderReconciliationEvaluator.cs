using AlphaZero.Modules.Payments.Domain.Ledger;

namespace AlphaZero.Modules.Payments.Domain.Reconciliation;

public sealed record ReconciliationFindingCandidate(
    ReconciliationFindingSeverity Severity,
    string Kind,
    Guid? AggregateId,
    string Detail);

public sealed record LedgerLineSnapshot(
    Guid Id,
    Guid EntryId,
    Guid AccountId,
    string Direction,
    decimal Amount,
    string Currency,
    Guid? TenantId,
    Guid? AccountTenantId,
    string? AccountRole,
    bool AccountExists);

public sealed record LedgerEntrySnapshot(
    Guid Id,
    string Type,
    Guid? TenantId,
    Guid? ProviderAccountId,
    Guid? ProviderTransactionId,
    bool ProviderTransactionExists,
    IReadOnlyList<LedgerLineSnapshot> Lines);

public sealed record ProviderTransactionLedgerSnapshot(
    Guid Id,
    Guid ProviderAccountId,
    string ExternalTransactionId,
    string Type,
    string Direction,
    decimal Amount,
    string Currency,
    decimal FeeAmount,
    DateTime OccurredAt,
    IReadOnlyList<string> LinkedLedgerEntryTypes);

public sealed record MirrorProductSnapshot(
    Guid ProductId,
    Guid TenantId,
    string ItemType,
    Guid ItemId,
    string TargetResourceArn,
    string SourceAvailability,
    long SourceVersion);

public sealed record SourceCoursePlanSnapshot(
    Guid TenantId,
    Guid CourseId,
    Guid CoursePlanId,
    string TargetResourceArn,
    string Availability,
    long SourceVersion);

public sealed record PendingSessionSnapshot(
    Guid SessionId,
    Guid TenantId,
    Guid ProviderAccountId,
    string? ExternalCheckoutId,
    DateTime CreatedAt);

public sealed record UnappliedMovementSnapshot(
    Guid ProviderTransactionId,
    Guid ProviderAccountId,
    string ExternalTransactionId,
    decimal GrossAmount,
    string Currency,
    DateTime OccurredAt,
    bool HasAppliedOrReturnedEntry,
    decimal NetUnappliedLedgerAmount);

public sealed record UnappliedReviewCaseSnapshot(
    Guid CaseId,
    Guid ProviderAccountId,
    string Status,
    decimal Amount,
    string Currency,
    DateTime CreatedAt);

public sealed record UnappliedAccountBalanceSnapshot(
    Guid AccountId,
    Guid ProviderAccountId,
    string Currency,
    decimal LedgerCreditMinusDebit);

public sealed record AcademyPayableBalanceSnapshot(
    Guid AccountId,
    Guid? TenantId,
    Guid? ProviderAccountId,
    string Currency,
    decimal BalanceCreditMinusDebit);

public static class NonProviderReconciliationEvaluator
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> AllowedEntryTypesByTxType =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Capture"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.Capture),
                nameof(LedgerEntryType.UnappliedReceipt),
                nameof(LedgerEntryType.ApplyUnappliedFunds)
            },
            ["Refund"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.RefundReversal),
                nameof(LedgerEntryType.ReturnUnappliedFunds)
            },
            ["Payout"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.ProviderPayout)
            },
            ["DisputeWithdrawal"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.DisputeLoss)
            },
            ["DisputeReinstatement"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.DisputeWon)
            },
            ["Transfer"] = new(StringComparer.OrdinalIgnoreCase)
            {
                nameof(LedgerEntryType.Settlement),
                nameof(LedgerEntryType.ProviderPayout),
                nameof(LedgerEntryType.ReturnUnappliedFunds),
                nameof(LedgerEntryType.ManualAdjustment)
            }
        };

    public static bool IsNonProviderKind(ReconciliationRunKind kind) =>
        kind is ReconciliationRunKind.LedgerInternal
            or ReconciliationRunKind.MirrorVsCourses
            or ReconciliationRunKind.StaleSessions
            or ReconciliationRunKind.UnappliedReceipts
            or ReconciliationRunKind.NegativePayables;

    public static IReadOnlyList<ReconciliationFindingCandidate> EvaluateLedgerInternal(
        IReadOnlyList<LedgerEntrySnapshot> entries,
        IReadOnlyList<ProviderTransactionLedgerSnapshot> transactions,
        IReadOnlyList<LedgerLineSnapshot> orphanLines)
    {
        var findings = new List<ReconciliationFindingCandidate>();

        foreach (var entry in entries)
        {
            if (entry.ProviderTransactionId is { } txId && !entry.ProviderTransactionExists)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "OrphanLedgerEntry",
                    entry.Id,
                    $"LedgerEntry '{entry.Id}' references missing ProviderTransaction '{txId}'."));
            }

            if (entry.Lines.Count < 2)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "InvalidLedgerEntry",
                    entry.Id,
                    $"LedgerEntry '{entry.Id}' ({entry.Type}) has {entry.Lines.Count} line(s); at least 2 are required."));
                continue;
            }

            var currencies = entry.Lines
                .Select(l => l.Currency)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (currencies.Length != 1)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "MixedCurrencyLedgerEntry",
                    entry.Id,
                    $"LedgerEntry '{entry.Id}' mixes currencies: {string.Join(", ", currencies)}."));
            }

            decimal debits = 0m;
            decimal credits = 0m;

            foreach (var line in entry.Lines)
            {
                if (!line.AccountExists)
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Critical,
                        "OrphanLedgerLine",
                        line.Id,
                        $"LedgerLine '{line.Id}' on entry '{entry.Id}' references missing LedgerAccount '{line.AccountId}'."));
                }

                if (line.Amount <= 0m)
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Critical,
                        "InvalidLedgerLineAmount",
                        line.Id,
                        $"LedgerLine '{line.Id}' on entry '{entry.Id}' has non-positive amount {line.Amount} {line.Currency}."));
                }

                if (!HasValidMinorUnits(line.Amount, line.Currency))
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Critical,
                        "MinorUnitViolation",
                        line.Id,
                        $"LedgerLine '{line.Id}' violates minor-unit precision for {line.Currency}: {line.Amount}."));
                }

                if (line.TenantId is not null && line.TenantId != entry.TenantId)
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Critical,
                        "TenantScopeMismatch",
                        line.Id,
                        $"LedgerLine '{line.Id}' tenant '{line.TenantId}' does not match entry '{entry.Id}' tenant '{entry.TenantId}'."));
                }

                if (string.Equals(line.Direction, nameof(LedgerDirection.Debit), StringComparison.OrdinalIgnoreCase))
                    debits += line.Amount;
                else if (string.Equals(line.Direction, nameof(LedgerDirection.Credit), StringComparison.OrdinalIgnoreCase))
                    credits += line.Amount;
                else
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Critical,
                        "InvalidLedgerDirection",
                        line.Id,
                        $"LedgerLine '{line.Id}' has invalid direction '{line.Direction}'."));
                }
            }

            if (currencies.Length == 1 && debits != credits)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "UnbalancedLedgerEntry",
                    entry.Id,
                    $"LedgerEntry '{entry.Id}' is unbalanced ({currencies[0]}): debits={debits}, credits={credits}, delta={debits - credits}."));
            }
        }

        foreach (var orphanLine in orphanLines)
        {
            findings.Add(new ReconciliationFindingCandidate(
                ReconciliationFindingSeverity.Critical,
                "OrphanLedgerLine",
                orphanLine.Id,
                $"LedgerLine '{orphanLine.Id}' references missing parent LedgerEntry '{orphanLine.EntryId}'."));
        }

        foreach (var tx in transactions)
        {
            if (!HasValidMinorUnits(tx.Amount, tx.Currency) || !HasValidMinorUnits(tx.FeeAmount, tx.Currency))
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "MinorUnitViolation",
                    tx.Id,
                    $"ProviderTransaction '{tx.ExternalTransactionId}' violates minor-unit precision for {tx.Currency} (amount={tx.Amount}, fee={tx.FeeAmount})."));
            }

            if (tx.LinkedLedgerEntryTypes.Count == 0)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "MissingLedgerEntryForTransaction",
                    tx.Id,
                    $"ProviderTransaction '{tx.ExternalTransactionId}' ({tx.Type}, {tx.Amount} {tx.Currency}) has no linked LedgerEntry."));
                continue;
            }

            if (AllowedEntryTypesByTxType.TryGetValue(tx.Type, out var allowedTypes)
                && !tx.LinkedLedgerEntryTypes.Any(t => allowedTypes.Contains(t)))
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "UnexpectedLedgerEntryType",
                    tx.Id,
                    $"ProviderTransaction '{tx.ExternalTransactionId}' ({tx.Type}) only links to entry type(s): {string.Join(", ", tx.LinkedLedgerEntryTypes)}."));
            }
        }

        return findings;
    }

    public static IReadOnlyList<ReconciliationFindingCandidate> EvaluateMirrorVsCourses(
        IReadOnlyList<MirrorProductSnapshot> mirrors,
        IReadOnlyList<SourceCoursePlanSnapshot> sourcePlans)
    {
        var findings = new List<ReconciliationFindingCandidate>();
        var coursePlanMirrors = mirrors
            .Where(m => string.Equals(m.ItemType, "CoursePlan", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var sourceByPlanId = sourcePlans.ToDictionary(s => s.CoursePlanId);
        var mirrorByPlanId = new Dictionary<Guid, MirrorProductSnapshot>(coursePlanMirrors.Count);

        foreach (var mirror in coursePlanMirrors)
        {
            mirrorByPlanId[mirror.ItemId] = mirror;
            var mirrorIsSellable = string.Equals(mirror.SourceAvailability, "Available", StringComparison.OrdinalIgnoreCase);

            if (!sourceByPlanId.TryGetValue(mirror.ItemId, out var source))
            {
                findings.Add(new ReconciliationFindingCandidate(
                    mirrorIsSellable ? ReconciliationFindingSeverity.Critical : ReconciliationFindingSeverity.Warning,
                    "MirrorMissingInSource",
                    mirror.ProductId,
                    $"Product mirror '{mirror.ProductId}' (CoursePlan '{mirror.ItemId}') is missing in Courses (mirror availability='{mirror.SourceAvailability}')."));
                continue;
            }

            var sourceIsAvailable = string.Equals(source.Availability, "Available", StringComparison.OrdinalIgnoreCase);

            if (mirror.TenantId != source.TenantId
                || !string.Equals(mirror.TargetResourceArn, source.TargetResourceArn, StringComparison.Ordinal))
            {
                findings.Add(new ReconciliationFindingCandidate(
                    mirrorIsSellable ? ReconciliationFindingSeverity.Critical : ReconciliationFindingSeverity.Warning,
                    "MirrorArnMismatch",
                    mirror.ProductId,
                    $"Product mirror '{mirror.ProductId}' identity mismatch against Courses plan '{source.CoursePlanId}' (mirror tenant={mirror.TenantId}, arn='{mirror.TargetResourceArn}'; source tenant={source.TenantId}, arn='{source.TargetResourceArn}')."));
                continue;
            }

            if (mirrorIsSellable && !sourceIsAvailable)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "SellableMirrorUnavailableInSource",
                    mirror.ProductId,
                    $"Sellable Product mirror '{mirror.ProductId}' (CoursePlan '{mirror.ItemId}') is Unavailable in Courses (mirror v{mirror.SourceVersion}, source v{source.SourceVersion})."));
            }
            else if (!mirrorIsSellable && sourceIsAvailable)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "MirrorStaleUnavailable",
                    mirror.ProductId,
                    $"Product mirror '{mirror.ProductId}' (CoursePlan '{mirror.ItemId}') is Unavailable in Payments but Available in Courses (mirror v{mirror.SourceVersion}, source v{source.SourceVersion})."));
            }
            else if (mirror.SourceVersion != source.SourceVersion)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "MirrorVersionDrift",
                    mirror.ProductId,
                    $"Product mirror '{mirror.ProductId}' (CoursePlan '{mirror.ItemId}') version drift: mirror v{mirror.SourceVersion} vs source v{source.SourceVersion}."));
            }
        }

        foreach (var source in sourcePlans)
        {
            if (string.Equals(source.Availability, "Available", StringComparison.OrdinalIgnoreCase)
                && !mirrorByPlanId.ContainsKey(source.CoursePlanId))
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Info,
                    "SourcePlanNotMirrored",
                    source.CoursePlanId,
                    $"Available Courses plan '{source.CoursePlanId}' (tenant '{source.TenantId}') has no Product mirror in Payments."));
            }
        }

        return findings;
    }

    public static IReadOnlyList<ReconciliationFindingCandidate> EvaluateStaleSessions(
        IReadOnlyList<PendingSessionSnapshot> pendingSessions,
        DateTime utcNow,
        TimeSpan slaThreshold,
        TimeSpan missingExternalIdGrace)
    {
        var normalizedNow = PaymentTimestamps.NormalizeUtc(utcNow);
        var findings = new List<ReconciliationFindingCandidate>();

        foreach (var session in pendingSessions)
        {
            var createdAt = PaymentTimestamps.NormalizeUtc(session.CreatedAt);
            var age = normalizedNow - createdAt;

            if (string.IsNullOrWhiteSpace(session.ExternalCheckoutId) && age >= missingExternalIdGrace)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "StaleCheckoutSessionMissingExternalId",
                    session.SessionId,
                    $"Pending CheckoutSession '{session.SessionId}' has no ExternalCheckoutId after {age.TotalMinutes:F0}m (grace={missingExternalIdGrace.TotalMinutes:F0}m)."));
            }
            else if (age >= slaThreshold)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "StalePendingCheckoutSession",
                    session.SessionId,
                    $"Pending CheckoutSession '{session.SessionId}' exceeded SLA threshold ({age.TotalHours:F1}h >= {slaThreshold.TotalHours:F1}h)."));
            }
        }

        return findings;
    }

    public static IReadOnlyList<ReconciliationFindingCandidate> EvaluateUnappliedReceipts(
        IReadOnlyList<UnappliedMovementSnapshot> movements,
        IReadOnlyList<UnappliedReviewCaseSnapshot> openCases,
        IReadOnlyList<UnappliedAccountBalanceSnapshot> unappliedAccountBalances,
        DateTime utcNow,
        TimeSpan agingThreshold)
    {
        var normalizedNow = PaymentTimestamps.NormalizeUtc(utcNow);
        var findings = new List<ReconciliationFindingCandidate>();

        var explainedByAccountCurrency = new Dictionary<(Guid ProviderAccountId, string Currency), decimal>();

        foreach (var movement in movements)
        {
            var key = (movement.ProviderAccountId, movement.Currency);
            explainedByAccountCurrency[key] =
                explainedByAccountCurrency.GetValueOrDefault(key) + movement.NetUnappliedLedgerAmount;

            if (!movement.HasAppliedOrReturnedEntry && movement.NetUnappliedLedgerAmount > 0m)
            {
                var age = normalizedNow - PaymentTimestamps.NormalizeUtc(movement.OccurredAt);
                if (age >= agingThreshold)
                {
                    findings.Add(new ReconciliationFindingCandidate(
                        ReconciliationFindingSeverity.Warning,
                        "AgingUnappliedMovement",
                        movement.ProviderTransactionId,
                        $"Unapplied movement '{movement.ExternalTransactionId}' ({movement.NetUnappliedLedgerAmount} {movement.Currency}) has been open for {age.TotalHours:F1}h (threshold={agingThreshold.TotalHours:F1}h)."));
                }
            }
        }

        foreach (var reviewCase in openCases)
        {
            var age = normalizedNow - PaymentTimestamps.NormalizeUtc(reviewCase.CreatedAt);
            if (age >= agingThreshold)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Warning,
                    "AgingUnappliedReviewCase",
                    reviewCase.CaseId,
                    $"UnappliedReceipt review case '{reviewCase.CaseId}' ({reviewCase.Status}, {reviewCase.Amount} {reviewCase.Currency}) has been open for {age.TotalHours:F1}h (threshold={agingThreshold.TotalHours:F1}h)."));
            }
        }

        var checkedKeys = new HashSet<(Guid ProviderAccountId, string Currency)>();
        foreach (var account in unappliedAccountBalances)
        {
            var key = (account.ProviderAccountId, account.Currency);
            checkedKeys.Add(key);
            var explained = explainedByAccountCurrency.GetValueOrDefault(key);

            if (account.LedgerCreditMinusDebit != explained)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "UnappliedFundsBalanceMismatch",
                    account.AccountId,
                    $"UnappliedFunds balance mismatch for provider account '{account.ProviderAccountId}' ({account.Currency}): Ledger={account.LedgerCreditMinusDebit}, explained movements={explained}, delta={account.LedgerCreditMinusDebit - explained}."));
            }
        }

        foreach (var (key, explained) in explainedByAccountCurrency)
        {
            if (checkedKeys.Contains(key) || explained == 0m)
                continue;

            findings.Add(new ReconciliationFindingCandidate(
                ReconciliationFindingSeverity.Critical,
                "UnappliedFundsBalanceMismatch",
                key.ProviderAccountId,
                $"UnappliedFunds Ledger account missing for provider account '{key.ProviderAccountId}' ({key.Currency}) with explained unapplied movements={explained}."));
        }

        return findings;
    }

    public static IReadOnlyList<ReconciliationFindingCandidate> EvaluateNegativePayables(
        IReadOnlyList<AcademyPayableBalanceSnapshot> payables)
    {
        var findings = new List<ReconciliationFindingCandidate>();

        foreach (var payable in payables)
        {
            if (payable.BalanceCreditMinusDebit < 0m)
            {
                findings.Add(new ReconciliationFindingCandidate(
                    ReconciliationFindingSeverity.Critical,
                    "NegativePayable",
                    payable.AccountId,
                    $"AcademyPayable account '{payable.AccountId}' (tenant={payable.TenantId}, providerAccount={payable.ProviderAccountId}, {payable.Currency}) has negative balance {payable.BalanceCreditMinusDebit}."));
            }
        }

        return findings;
    }

    private static bool HasValidMinorUnits(decimal amount, string currency)
    {
        if (!Money.TryGetExponent(currency, out var exponent))
            return false;

        var scale = exponent switch
        {
            0 => 1m,
            2 => 100m,
            3 => 1000m,
            _ => (decimal)Math.Pow(10, exponent)
        };

        var scaled = amount * scale;
        return decimal.Truncate(scaled) == scaled;
    }
}
