# Security audit, 2026-12-25: scope and coverage

Status: **in progress**

This repository is public, so this document records only what was reviewed and how. Findings, their number, and
their locations are not published here. They are delivered to the repository owner privately.

## What was reviewed

- Commit: `44c66b3aae58917189d11312c009252d4938aba0`
- Size: 992 files in 102 review units
- In scope: `src/alphazero-api`, `src/lambdas`, `src/workers`, `src/shared`, `infrastructure`,
  `.github/workflows`, `scripts`, `Directory.Packages.props`, `nuget.config`, `aspire.config.json`,
  `cdk.context.json`
- Out of scope: `src/alphazero-frontend`, `UIDemo`

## Method

Read-only source review with the skill in `.claude/skills/security-audit`, in Unit Review mode. No target code was
built or run, no deployed service was contacted, and no source file was changed. Results are claims from reading the
code, not reproduced exploits.

| Pass | Status |
|---|---|
| Unit review | Complete, 102 of 102 units |
| Second check of the unit review | Complete |
| Cross-unit pass, round 1, with second check | Complete |
| Lifecycle pass (sessions, tokens, codes, grants) | In progress |
| History lens | Pending |
| Variant search | Pending |
| Chain step | Pending |
| Final report | Pending |

## Not covered

- Dependency advisories: the only npm lockfiles are in the excluded paths, and the .NET projects have no
  `packages.lock.json`.
- Cross-unit pass, round 2, and the dependency-parser pass, which need dependency source code.
- An entry-point pass over all routes as one set. The endpoint files were read in the unit review.
- Settings of deployed AWS, Cloudflare, and proxy services, which the repository does not show.
- `.env.example`: the repository root has no such file.
