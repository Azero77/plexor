# Remediation Planning Session Prompt

```text
/ask-matt

Start a release-remediation planning session for Payments Slice 4 (Stripe). This session is for decisions and questions, not implementation. Do not edit source, tests, config, scripts, or commit anything yet.

Read these first, in this order:
1. `.scratch/payments-slice-4/manual-e2e-report.md`
2. `.scratch/payments-slice-4/artifacts/29-final-state.txt`
3. The specific evidence artifacts linked from each finding below.
4. `.agents/skills/ask-matt/SKILL.md` (the `/ask-matt` router) if it is not auto-loaded.

Use `/ask-matt` to confirm the flow. Because we are in a working repository and need a multi-session build decision, the expected path is:
- `/grill-with-docs` (drives `/grilling`) for the decision interview and a written decision record.
- Use `/diagnosing-bugs` only where a root cause is not yet tight enough (especially D1 and D2); do not let diagnosis replace the release decisions.
- After the interview, use `/to-spec` and `/to-tickets` to turn the agreed remediation into tracer-bullet tickets with explicit blocking edges.
- Use `/plan-eng-review` to stress-test the resulting plan before any `/implement` session starts.

Your role: remediation lead and release gatekeeper. Interview me one question at a time. For each question, state the decision needed, give 2–3 concrete options with trade-offs, and recommend one. Do not ask me to re-explain the report; read it and quote the relevant finding. Do not accept vague answers: ask for a concrete decision, owner, and acceptance evidence. Record every decision in `.scratch/payments-slice-4/remediation-decisions.md`.

The current release verdict is FAIL: 20 PASS / 2 FAIL / 3 BLOCKED. The known findings are:

- D1 — Critical — real Stripe dispute events arrived before the capture webhook and were skipped as `UnappliedCaptureDispute`; the real dispute `du_1Up7UQGaoSboSy2gd22olPa0` has no local Dispute/withdrawal/ledger row and Purchase E remains Paid. Need a fix and a repair/backfill decision.
- D2 — High — reconciliation initial lookback/watermark defect: first `LedgerVsProvider` run checked only 1 BalanceTransaction and missed older events. Need a fix, backfill, and acceptance test.
- D3 — High — no PR CI pipeline was found for deterministic signed Stripe fixture tests or the secret-gated Test smoke test. Need a CI ownership/location decision and a release gate.
- D4 — High — provider/route configuration errors return 500 stack traces, unique-constraint failures for duplicate/disabled routes, immutable-route update 500, empty-body disable 415, and 500 responses echo `Authorization: Bearer` (redacted in evidence). Need error-contract, security, and migration decisions.
- D5 — High — Adaptive route/account settlement validation gap and route uniqueness/immutability prevent a clean USD Adaptive purchase; GBP Adaptive on the US/USD account settles USD and triggers `StripeCaptureMismatch`. Need a product/configuration decision.
- D6 — Medium — documented student registration flow returns 403 `Auth.ManagedPrincipal` after `register-student` / `login-principal`; QA worked around it with the admin principal API. Need a fix or accepted-workaround decision.
- D7 — Low — `VerifiedLatePayment` is enforced but not persisted in a column or audit payload.
- D8 — Low — Stripe refund `failure_reason` is not persisted.
- D9 — Info/Low — `UnappliedReceipt` posts gross ProviderAsset without the provider fee; verify intended accounting.
- FAIL Story 24 — reconciliation initial-run miss plus recovery-to-Active not demonstrated.
- FAIL Story 25 — release-gate/CI missing.
- BLOCKED Story 4 — clean Adaptive successful purchase blocked by route/account constraints.
- BLOCKED Story 13 — elapsed `WindowExpired` path not live-tested.
- BLOCKED Story 23 — real Stripe payout blocked by no external account / restricted test key; synthetic signed payout path passed.
- BLOCKED Story 24 recovery — historical Stripe test-account drift keeps the account Degraded.

Ask about all of these, in this order or a better dependency order you justify:

1. Release bar: what exactly must be true to ship? Which findings are must-fix, which are accepted-risk, and who signs off?
2. D1: fix ordering/retry/upsert/reconciliation repair; how to backfill the existing real dispute; what customer/accounting evidence proves it is healed; is a feature flag or deploy-order constraint needed?
3. D2: correct watermark/initial-lookback behavior; whether to run a one-time repair/backfill; how to prevent recurrence; acceptance test and monitoring.
4. D3: where PR CI actually lives; who owns it; how signed fixtures and secret-gated smoke tests run without leaking credentials; what blocks a merge.
5. D4: expected HTTP/error contract; duplicate/immutable/disable behavior; how to remove the bearer-header leak; migration/backfill and security verification.
6. D5: product decision for Adaptive routes (validate against account settlement capability, support USD Adaptive via route migration, restrict to compatible accounts, or drop the test route); data migration and customer impact.
7. D6: registration/login fix owner and acceptance criteria, or explicitly accepted workaround and documentation.
8. D7–D9: include now or defer with a ticket and risk acceptance; define the ledger/audit semantics before changing schema.
9. Blocked items: what evidence is sufficient for Stories 4, 13, 23, and 24 recovery; which need external setup, test-account changes, or a written environment waiver; what must not be marked PASS without live proof.
10. Test data and environment cleanup: what to do with synthetic events, test purchases/refunds/disputes, probe charges, negative ledger balances, Degraded provider status, and unresolved findings before shipping; whether cleanup is a ticket or a runbook step.
11. Rollout: migrations, feature flags, deploy order, observability, alerting, rollback, support/customer communication, and who owns the release.
12. Final verification: which tests/CI gates, manual retests, and sign-off evidence are required; what is explicitly out of scope for this release.

End the session with:
- `.scratch/payments-slice-4/remediation-decisions.md` containing one decision per finding, owner, acceptance evidence, and accepted risks.
- A proposed ticket list with blockers, ordered for implementation.
- A short go/no-go recommendation with unresolved questions.

Do not start `/implement` in this session. The goal is to leave with decisions and an executable plan, not code.
```

## Suggested first message after pasting

```text
Read the report and artifacts, run `/ask-matt`, then ask me the first decision question. Start with the release bar and D1.
```
