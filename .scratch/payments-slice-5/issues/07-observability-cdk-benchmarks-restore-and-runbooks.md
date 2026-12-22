# 07: Observability, Synth-Only Alarms CDK, §16.6 Benchmarks, Restore Rehearsal & Runbooks

**What to build:** Wire OpenTelemetry meters, health checks, and structured logs for Payments; add synth-only `PaymentsObservabilityStack` (SNS + CloudWatch alarms + optional RDS health alarms); build the parameterized §16.6 PostgreSQL benchmark harness; ship `scripts/payments/restore-rehearsal.sh` + automated Testcontainers restore test; and publish ops runbooks + Slice 5 API audit documentation.

**Blocked by:** 02, 04, 05, 06

**Status:** ready-for-agent

- [ ] `AlphaZero.Payments` OpenTelemetry `Meter` + health checks expose: webhook ingest latency, stuck/failed webhooks, archive upload failures, archive missing-within-90d errors, reconciliation run duration/age/staleness (per kind & provider), critical findings (`BalanceDrift`, `UnappliedCaptureDispute`, `StaleSettlement`, `NegativePayable`), lock waits / trigger failures, and analytics rebuild duration.
- [ ] `infrastructure/AlphaZero.Cdk/Stacks/PaymentsObservabilityStack.cs` (wired in `Program.cs`, **synth-only — no `cdk deploy`**) creates an SNS alarms topic + CloudWatch alarms for reconciler failures, `Critical` `UnappliedCaptureDispute`/`BalanceDrift`, **24h ShamCash watermark warning lag**, missing archive object inside 90d, stuck webhook backlog, and optional parameterized RDS health alarms (`rdsInstanceIdentifier` CDK context, creating zero new RDS instances).
- [ ] `dotnet build infrastructure/AlphaZero.Cdk && npx cdk synth` passes cleanly with template assertions verifying `StorageStack` archive bucket properties and `PaymentsObservabilityStack` alarms/SNS topic.
- [ ] Parameterized §16.6 PostgreSQL benchmark harness supports both a CI-safe smoke tier and full 30-day @ 10× assumed peak-day baseline tier, measuring p50/p95 + table/index bytes + working set for all 7 §16.6 paths and outputting a markdown report explicitly labeling the forecast as assumed pending Product confirmation.
- [ ] `scripts/payments/restore-rehearsal.sh` + an automated Testcontainers PostgreSQL test run `pg_dump` -> restore into fresh DB -> `LedgerInternal` reconciliation pass criterion + `WebhookEventPayloads` manifest verification.
- [ ] `docs/runbooks/payments-operations.md` documents the incident ladder, ShamCash/Stripe degradation & recovery, stale settlement/negative payable handling, RDS PITR `BackupRetention` (`≥ 7d`, target `35d`) pre-deploy checklist, and external legal/compliance release gates (`TODOS.md`).
- [ ] `docs/api-audit/08-payments-slice5.md` and `docs/api-audit/TODO.md` document every new Slice 5 FastEndpoint.
