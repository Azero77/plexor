# 03: Stripe Disputes Lifecycle, Fee Accounting & Conditional Revocation

**What to build:** Implement the `Dispute` Domain aggregate, `DisputeLoss` and `DisputeWon` postings in `LedgerPostingFactory`, the `guard_dispute_transition()` PostgreSQL trigger refinement for one-time `ProviderDisputeFee` stamping across `Open`/`Lost` transitions and minor-unit validation, and `StripeEventNormalizer` + `NormalizedActionExecutor` handling for `charge.dispute.created`, `charge.dispute.funds_withdrawn`, `charge.dispute.funds_reinstated`, and `charge.dispute.closed` with out-of-order convergence and conditional Courses access revocation.

**Blocked by:** 01: Stripe SDK, Adaptive Pricing Checkout & Signed Webhook Capture; 02: Stripe Refund Requests, Platform Issuance & Provider-Originated Refunds.

**Status:** ready-for-agent

- [ ] Additive SQL migration updates `guard_dispute_transition()` to allow a one-time stamp of `ProviderDisputeFee` (`OLD."ProviderDisputeFee" = 0`) while `Status = 'Open'` or `'Lost'` and enforces `enforce_minor_units(NEW."ProviderDisputeFee", NEW."Currency")` on `UPDATE`.
- [ ] `Dispute` aggregate (`Open -> Won | Lost`) implements `OpenFromProvider`, `RecordFundsWithdrawn`, `RecordFundsReinstated`, `ResolveWon`, `ResolveLost`, and `Reconstitute`.
- [ ] `LedgerPostingFactory` implements `DisputeLoss` (pro rata `Dr AcademyPayable + Dr PlatformRevenue / Cr ProviderAsset` plus `Dr ProviderFees / Cr ProviderAsset` when `ProviderDisputeFee > 0`) and `DisputeWon` (`Dr ProviderAsset / Cr AcademyPayable + Cr PlatformRevenue`, plus optional fee credit only when Stripe reports a refunded fee).
- [ ] `charge.dispute.created` records `Dispute(Open)` with zero Ledger write, zero Q41 deduction, and unchanged `Purchase.Status`.
- [ ] `charge.dispute.funds_withdrawn` upserts `Dispute(Open)` if delivered before `created`, stamps `ProviderDisputeFee`, inserts `ProviderTransaction(DisputeWithdrawal, Amount = dispute.Amount, Fee = disputeFee)`, posts `DisputeLoss` (even on an already-refunded Purchase, allowing negative Academy Payable + `Critical` finding), reduces Q41 `Remaining Refundable`, and advances `Purchase.RecordLostDispute` if `Dispute.Status == Lost`.
- [ ] `charge.dispute.funds_reinstated` records `ProviderTransaction(DisputeReinstatement)` and posts `DisputeWon`, removing Q41 exposure (or fails cleanly for outbox retry if `DisputeLoss` has not yet arrived).
- [ ] `charge.dispute.closed` transitions paperwork (`Open -> Won | Lost`, using insert-`Open` + flush + update if delivered before `created`) with zero Ledger write; on `Lost`, publishes `PurchaseAccessRevocationRequestedIntegrationEvent(CauseType = Dispute)` exactly once using the immutable Dispute resolution audit ID and advances `Purchase.Status` when `DisputeLoss` exists.
- [ ] Dispute events targeting an unapplied capture (no `Purchase` row) record a `Critical` reconciliation finding instead of looping in `WebhookSweeperWorker`.
- [ ] Unit, deterministic fixture (`open -> withdrawn -> reinstated -> closed`, `open -> withdrawn -> lost -> closed`, close-before-withdrawal, partial dispute, dispute on already-refunded Purchase), PostgreSQL trigger, and Cross-Module Courses revocation tests pass.
