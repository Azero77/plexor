# 04: Analytics Projections & Five Partitioned MVP Endpoints

**What to build:** Implement `ProductDailyPurchases` slice rebuild command/worker (`ProductDailyPurchasesRefreshWorker` + `POST /payments/analytics/rebuild`) with exact UTC-day Ledger line attribution (including negative `DisputeWon` reinstatement netting) and expose all 5 MVP analytics FastEndpoints strictly partitioned by `(ProviderAccountId, SettlementCurrency)`.

**Blocked by:** 02

**Status:** done

- [x] `RebuildProductDailyPurchases` rebuilds one `(TenantId, ProviderAccountId, Day)` UTC slice via delete + insert inside a single transaction, stamping `RefreshedAt`.
- [x] Captures (`Capture` / `ApplyUnappliedFunds`) aggregate into `PurchaseCount`, `GrossAmount`, `CommissionAmount`, `NetAcademyAmount` by `("PaidAt" AT TIME ZONE 'UTC')::date`.
- [x] Reversals (`RefundReversal` / `DisputeLoss`) aggregate into `RefundCount` (+1) and `Refunded*Amount` sourced from the entry's own `AcademyPayable` + `PlatformRevenue` Ledger lines (excluding `ProviderFees`).
- [x] `DisputeWon` reinstatements net as **negative** `RefundedGrossAmount` / `RefundedCommissionAmount` / `RefundedNetAcademyAmount` on the reinstatement UTC day (`AcademyPayable` + `PlatformRevenue` legs only) with `RefundCount` unchanged, never mutating closed past days.
- [x] Dark-safe configurable `ProductDailyPurchasesRefreshWorker` refreshes a sliding UTC-day window (default last 3 days + catch-up watermark).
- [x] All 5 MVP analytics endpoints enforce strict `(ProviderAccountId, SettlementCurrency)` partitioning (zero cross-account / cross-currency totals) with Academy scoping (`payments:ViewAnalytics`) and Platform scoping (`payments:ViewPlatformAnalytics`):
  1. `GET /payments/analytics/revenue`
  2. `GET /payments/analytics/transactions` + `GET /payments/analytics/transactions/{PurchaseId:guid}` drill-down
  3. `GET /payments/analytics/refund-rate`
  4. `GET /payments/analytics/top-products`
  5. `GET /payments/analytics/settlement-position` (backed live by `SettlementPolicy` from ticket 02)
- [x] PostgreSQL integration test verifies `Capture -> DisputeLoss -> DisputeWon` across **3 separate UTC days**: daily `Refunded*Amount` is negative on day 3, `RefundCount` stays `1`, and cumulative `Gross − Refunded*` equals exact Ledger net.
- [x] HTTP E2E tests confirm zero cross-provider/cross-currency aggregation and tenant isolation.
