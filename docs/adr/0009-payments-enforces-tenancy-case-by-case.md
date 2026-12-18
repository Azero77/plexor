# Payments enforces tenancy case-by-case instead of via a global query filter

**Status:** accepted (2026-11-29)

## Context

Other AlphaZero modules enforce tenant isolation through `IDomainTenantOwned` and global Entity Framework query filters. In Payments, core accounting and provider structures (`LedgerAccounts`, `LedgerEntries`, `ProviderAccounts`, `WebhookEvents`, `ReconciliationRuns`, and unmatched `UnappliedFunds`) legitimately hold `TenantId = NULL` or operate across Platform and provider boundaries.

## Decision

Payments does not apply a blanket global EF query filter across its financial engine. Only student- and Academy-facing aggregates carry explicit tenant ownership checks, while unfiltered money tables require explicit tenant, provider-account, or currency scope in every query contract and Platform-overview paths follow the named-bypass discipline established in ADR-0001.

## Consequences

- Tenant scoping on Ledger, review, and reconciliation queries is enforced by explicit query parameters, handler authorization checks, and architecture tests rather than an ambient EF filter.
- Unmatched provider movements can be recorded safely into provider-scoped Unapplied Funds before any Academy tenant is attributable.
