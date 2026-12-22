# 01: Slice 5 Schema Migration & Academy Risk Overrides

**What to build:** Add the idempotent additive SQL migration `20261223000000_Slice5OperationsAndReporting.sql` (registering it in `PaymentsSqlMigrationRunner`), update persistence mappers/EF entities as needed, and implement `AcademyProviderRiskOverrides` domain policy, Application commands/queries, and FastEndpoints (`payments:ManageAcademySettings`).

**Blocked by:** None (can start immediately).

**Status:** ready-for-agent

- [ ] `20261223000000_Slice5OperationsAndReporting.sql` runs idempotently under `payments_migration` and adds:
  - Partial unique index `UQ_Settlements_ProviderTransactionId` on `"Payments"."Settlements" ("ProviderTransactionId") WHERE "ProviderTransactionId" IS NOT NULL`.
  - Check constraint `CK_ProviderCurrencyRoutes_HoldOrder` (`"DisputeHoldDays" >= "ShortHoldDays"`).
  - Updated `guard_risk_override()` enforcing `COALESCE(NEW."DisputeHoldDays", defaults."DisputeHoldDays") >= COALESCE(NEW."ShortHoldDays", defaults."ShortHoldDays")` alongside strengthening route defaults.
  - Nullable `"RawContentHash" varchar(64)` on `WebhookEventPayloads` (`CHECK ~ '^[0-9a-f]{64}$'` when non-null) and updated `guard_webhook_payload()` keeping it immutable once set.
  - Nullable `"AdjustmentLines" jsonb` on `PaymentReviewCases` (`CHECK (("Type" = 'ManualCorrection') = ("AdjustmentLines" IS NOT NULL))`) and updated `guard_review_case()` keeping it immutable after insert.
- [ ] `PaymentsSqlMigrationRunner.cs` registers the migration and `PaymentsSchemaTests.cs` verifies migration history, every new constraint/index, and trigger rejection cases (including confirming `ProductDailyPurchases` allows negative `Refunded*Amount` with no `>= 0` constraint).
- [ ] `ProviderCurrencyRoute` domain validation also enforces `DisputeHoldDays >= ShortHoldDays` (with `Reconstitute` unaffected for hydration).
- [ ] `AcademyProviderRiskOverrides` supports `PUT /payments/tenants/{TenantId:guid}/routes/{RouteId:guid}/risk-overrides` and `GET /payments/providers/routes/{RouteId:guid}/risk-overrides` (`payments:ManageAcademySettings`), enforcing sparse stricter-only values, `effectiveDisputeHoldDays >= effectiveShortHoldDays`, and writing `PaymentsAuditLogs`.
- [ ] Unit and PostgreSQL integration tests pass for all migration constraints/triggers and risk-override CRUD/error paths.
