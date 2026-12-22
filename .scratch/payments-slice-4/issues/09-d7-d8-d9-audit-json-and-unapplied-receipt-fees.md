# 09: T5 — D7, D8, D9: Audit Payload Enrichment & UnappliedReceipt Fee Accounting

**What to build:** Add `verifiedLatePayment: true/false` to `CapturePurchase` audit JSON (`D7`), add nullable `failureReason` to `RefundFailed` audit JSON (`D8`), and update `LedgerPosting.UnappliedReceipt` to book balanced `ProviderFees` lines when `providerFee > 0` matching `Capture` convention (`D9`) while verifying downstream unapplied-funds refund/application paths clear gross `UnappliedFunds` without double-booking `ProviderFees`.

**Blocked by:** None (can start immediately).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D7–D9, §5 T5, §8 #4)

## Primary File Paths
- `src/alphazero-api/Modules/Payments/Application/Purchases/CapturePurchase.cs`
- `src/alphazero-api/Modules/Payments/Application/Webhooks/WebhookCommands.cs`
- `src/alphazero-api/Modules/Payments/Application/Aftercare/RefundCommands.cs`
- `src/alphazero-api/Modules/Payments/Domain/Ledger/LedgerPosting.cs`
- `src/alphazero-api/Modules/Payments/Application/Finance/ReviewCaseCommands.cs`
- `tests/Modules/Payments/Payments.UnitTests/` & `StripeCheckoutAndCaptureTests.cs` & `StripeRefundsAndRequestsTests.cs`

## Acceptance Criteria
- [ ] **D7:** Late `Expired -> Completed` capture audit JSON includes `verifiedLatePayment: true`; normal capture includes `verifiedLatePayment: false`.
- [ ] **D8:** `RefundFailed` audit JSON includes nullable `failureReason` (e.g., `"expired_or_canceled_card"`).
- [ ] **D9:** `providerFee = 1.30` on `25.58 USD` posts balanced `Dr ProviderAsset 25.58 / Cr UnappliedFunds 25.58` + `Dr ProviderFees 1.30 / Cr ProviderAsset 1.30` (net `ProviderAsset = 24.28 USD`). `providerFee = 0` omits zero-amount fee lines.
- [ ] Downstream unapplied-funds refund/application (`ReviewCaseCommands` and any sibling callers) verified to clear gross `UnappliedFunds` without double-booking `ProviderFees` (report verification result per §8 #4).
- [ ] Zero DB migrations; zero raw SQL ledger writes.
- [ ] Targeted unit/integration tests pass.
