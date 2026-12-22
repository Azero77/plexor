# 08: T4 — D5: Adaptive-Only MVP Policy & Stripe Account Settlement-Currency Validation

**What to build:** Enforce the Adaptive-only MVP policy on Stripe route create/enable (`PresentmentMode == Adaptive`, reject `Exact`, require `IntegrationCurrency == SettlementCurrency`), probe the connected Stripe account's supported settlement currencies (`409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`), fail closed on transient Stripe API lookup errors, keep unconditional unique constraint intact (zero migration), and update existing Stripe tests seeding `Exact` routes to `Adaptive` without affecting ShamCash `Exact` tests.

**Blocked by:** 05 (T1 — D4: shares `PaymentConfigurationCommands.cs` and route error conventions).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D5, §4.3, §5 T4, §8 #1)

## Primary File Paths
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeCheckoutProvider.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/Stripe/StripeClientFactory.cs`
- `src/alphazero-api/Modules/Payments/Application/Settings/PaymentConfigurationCommands.cs`
- `src/alphazero-api/Modules/Payments/Application/Providers/IProviderCapabilityRegistry.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Providers/ProviderCapabilityRegistry.cs`
- `tests/Modules/Payments/Payments.Tests.Integration/StripeCheckoutAndCaptureTests.cs` (and any other Stripe tests seeding `Exact` routes)

## Acceptance Criteria
- [ ] Stripe route create/enable rejects `PresentmentMode.Exact` with a standardized `ErrorOr` code (e.g., `ProviderCurrencyRoute.PresentmentModeUnsupported`, `400` or `409` — report exact choice per §8 #1).
- [ ] Requires `IntegrationCurrency == SettlementCurrency`.
- [ ] Queries connected Stripe account settlement currencies (default / enabled balance currencies); unsupported currency → `409 ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount`.
- [ ] Transient Stripe API lookup errors **fail closed** (route create/enable rejected, never silently allowed).
- [ ] Duplicate route still returns `409 ProviderCurrencyRoute.AlreadyExists` (unconditional unique constraint untouched; zero migration).
- [ ] Existing Stripe tests updated to `Adaptive` and passing; ShamCash `Exact` tests unaffected.
- [ ] Zero DB migrations; zero secrets logged.
