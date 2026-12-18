# Non-exact receipts book to Unapplied Funds liability and preserve incoming/outgoing movement provenance

**Status:** accepted (2026-11-29)

## Context

ShamCash marks an invoice `completed` on the first matching transfer even when partial or overpaid, and delivers late or unmatched incoming transfers as well as generic `outgoing` transfers via `/transactions` callbacks before finance resolves an `UnappliedReturn` or `ProviderSupport` reversal case. Overwriting `PaymentReviewCases.ProviderTransactionId` on `UnappliedReturn` resolution or restricting Ledger reference triggers solely to `Capture`/`Refund` types would drop incoming receipt provenance or block resolving pre-observed `Transfer` movements.

## Decision

Only exact in-window movements matching a locked `CheckoutSession` create a `Purchase` (while non-exact closed-invoice movements transition the `Pending` session to `Expired` to unblock retry). All partial, overpaid, duplicate, after-window, currency-mismatched, or unmatched incoming movements book as `UnappliedReceipt` (`Dr ProviderAsset / Cr UnappliedFunds`) until an evidence-backed maker/checker `PaymentReviewCase` (checking remaining unapplied balance net of `Approved` unresolved cases under movement lock) applies the exact Price amount or returns funds. Database reference checks allow `Transfer` alongside `Capture`/`Refund` in `ProviderTransactions`, and `PaymentReviewCases` keeps the incoming unapplied movement in `ProviderTransactionId` while recording the confirmed outgoing return movement in `ResolutionProviderTransactionId`.

## Consequences

- Confirmed external cash is never silently ignored or prematurely converted into course access, and remaining unapplied balances stay strictly derivable from Ledger entries and case links.
- Outgoing `/transactions` webhook observations (`Type = Transfer`) converge cleanly with finance-confirmed `UnappliedReturn` and `ProviderSupport` reversal resolutions via `(ProviderAccountId, ExternalTransactionId)` uniqueness.
