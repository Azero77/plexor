# Ledger integrity is enforced in PostgreSQL through a single posting function and tax-exclusive pricing

**Status:** accepted (2026-11-29)

## Context

Application-level validation and EF change tracking cannot prevent unbalanced entries, sub-minor-unit rounding dust, cross-tenant or cross-provider line leakage, or out-of-band updates to append-only money rows. Furthermore, dividing a tax-inclusive receipt by Commission Share would split a tax liability between Platform Revenue and Academy Payable.

## Decision

The runtime database role has no direct `INSERT`, `UPDATE`, or `DELETE` privileges on `LedgerEntries` or `LedgerLines` and must write exclusively through `"Payments".post_ledger_entry(jsonb)` guarded by deferred entry-balance, currency-exponent, tenant, and provider-partition triggers, alongside append-only mutation/truncate triggers. Prices and Ledger splits remain strictly tax-exclusive with provider tax calculation disabled in MVP.

## Consequences

- All financial entries must be constructed through `LedgerPostingFactory` (rounding one leg to currency exponent and deriving the remainder) and executed inside an ambient `ITransactionalCommand` transaction.
- Reversals and stale confirmed settlements may legitimately drive an Academy payable negative (emitting a Critical reconciliation finding) rather than omitting confirmed cash.
- Supporting tax later requires an explicit additive schema and Ledger-account migration.
