# 10: T6 — D3 / Story 25: GitHub Actions PR CI, Smoke Workflow & Makefile Targets

**What to build:** Add `.github/workflows/payments-stripe-ci.yml` (deterministic PR + `push` to `main` CI with zero secrets), `.github/workflows/payments-stripe-smoke.yml` (manual `workflow_dispatch` smoke workflow scoped to `environment: stripe-test`), and matching `Makefile` targets (`test-payments-unit`, `test-payments-integration`, `test-payments-stripe-smoke`).

**Blocked by:** None (can start immediately).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D3, §5 T6, §8 #3)

## Primary File Paths
- `.github/workflows/payments-stripe-ci.yml` *(new)*
- `.github/workflows/payments-stripe-smoke.yml` *(new)*
- `Makefile`

## Acceptance Criteria
- [ ] PR workflow triggers on `pull_request` and `push` to `main`, has **no** top-level `paths:` filter, has `concurrency` (`cancel-in-progress`), job timeout, passes zero secrets, runs `Payments.UnitTests` + deterministic `Payments.Tests.Integration` (explicitly excluding `StripeTestSmokeTests` while keeping `[StripeTestFact]` `BLOCKED` fallback intact).
- [ ] Smoke workflow uses `workflow_dispatch`, `environment: stripe-test`, `permissions: contents: read`, never runs on forks/untrusted PRs, skips cleanly as `BLOCKED` without secrets, and masks/passes secrets safely when configured.
- [ ] `Makefile` targets `test-payments-unit`, `test-payments-integration`, and `test-payments-stripe-smoke` mirror CI commands cleanly.
- [ ] Workflows parse cleanly (YAML validation) and `Makefile` targets are syntax-checked (`make -n`).
- [ ] Note Repo Admin follow-up (§8 #3): configure `stripe-test` environment/secrets/reviewers and `main` branch protection toggle.
- [ ] Zero secrets/JWTs/passwords committed.
