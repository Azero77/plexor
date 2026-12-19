# 01: Stripe SDK, Adaptive Pricing Checkout & Signed Webhook Capture

**What to build:** Wire `Stripe.net` (`53.3.0`) strictly inside Payments Infrastructure (`StripeOptions`, `StripeCheckoutProvider`, `StripeEventNormalizer`), add the Stripe webhook endpoint (`POST /payments/webhooks/stripe`), expand `Currencies` and `Money` exponents for Stripe Adaptive Pricing presentment currencies, enforce Stripe route risk minimums (`ShortHoldDays >= 14`, `ReserveRate >= 0.10`, `DisputeHoldDays >= 120`) while keeping historical `Reconstitute` intact, and align `PaymentsArchitectureTests` / `PaymentsApiFactory` / legacy unadapted-provider assertions so Checkout -> signed webhook capture -> Purchase -> Courses activation works end-to-end.

**Blocked by:** None (can start immediately).

**Status:** ready-for-agent

- [ ] `Stripe.net` (`53.3.0`) is referenced only in `Payments.Infrastructure` (`PaymentsArchitectureTests` forbids `Stripe.*` in `Domain`, `Application`, `Presentation`, and `IntegrationEvents`).
- [ ] `ProviderCurrencyRoute` enforces `ShortHoldDays >= 14`, `ReserveRate >= 0.10`, and `DisputeHoldDays >= 120` on `stripe` route creation while repositories use `ProviderCurrencyRoute.Reconstitute` for hydration.
- [ ] `StripeOptions` validates absolute HTTP(S) `SuccessUrl` (containing `{CHECKOUT_SESSION_ID}`) and `CancelUrl` when `"stripe"` is enabled (without breaking ShamCash-only test hosts), and `SupportedSettlementCurrencies` defaults to `["USD", "EUR", "GBP"]`.
- [ ] `StripeCheckoutProvider` creates hosted Checkout Sessions with `Idempotency-Key = CheckoutSessionId`, `client_reference_id`, inline minor-unit `price_data`, `adaptive_pricing.enabled` matching `PresentmentMode`, retrieves `ExistingExternalCheckoutId` on retry (handling `expired` and `complete` statuses cleanly), and uses `"Checkout.ProviderContract.*"` error codes on definitive 4xx rejections.
- [ ] `POST /payments/webhooks/stripe` verifies `Stripe-Signature` over raw request bytes (`throwOnApiVersionMismatch: false`, `IClock`-checked `Webhook.StaleSignature` vs `Webhook.InvalidSignature`, single `bypassCache: true` retry on rotated secret, and `livemode` vs `ProviderAccount.Environment` parity) before any DB write.
- [ ] `checkout.session.completed` and `checkout.session.async_payment_succeeded` fetch expanded `BalanceTransaction` outside DB transactions (failing for retry if null/transient), extract `presentment_details`, compute major-unit `FxRate` (null when currencies match), book `ExactCapture` (with `VerifiedLatePayment = true` when applicable), and route confirmed gross/currency mismatches to `UnappliedReceipt(Severity = Critical, ExpireLinkedSession = true)`.
- [ ] `checkout.session.expired` and `checkout.session.async_payment_failed` idempotently transition `Pending -> Expired` with an audit log entry; `payment_status = unpaid` and unsubscribed events resolve cleanly without infinite sweeper retries.
- [ ] Additive Slice 4 SQL migration seeds Stripe Adaptive Pricing ISO 4217 currencies into `Currencies` (mirrored in `Money.CurrencyExponents`), registered in `PaymentsSqlMigrationRunner` and verified in `PaymentsSchemaTests`.
- [ ] Deterministic unit, architecture, PostgreSQL integration, EF outbox, and Courses activation E2E tests pass for the Stripe checkout/capture/signature/Test-vs-Live fixture matrix.
