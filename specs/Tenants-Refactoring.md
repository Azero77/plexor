# Code Review Report — Tenants Module

> **Scope**
> - Module: `src/alphazero-api/Modules/Tenants` (full tree, excluding `bin/`/`obj/`) and `tests/Modules/Tenants/Tenants.UnitTests`
> - Fixed point: `origin/main` / `HEAD` (`8bdcbcd1`, branch `feat/payments-slice-5-ops-reporting`). `git diff main...HEAD -- src/alphazero-api/Modules/Tenants tests/Modules/Tenants` is empty, so this review covers the **entire module tree** rather than a diff.
> - Baseline checks: `Tenants.UnitTests` 45/45 pass; `ArchitectureTests` 5/5 pass (blind spot documented below). Static review only — endpoints/auth/runtime were not executed.
>
> **Spec sources**
> 1. `docs/api-audit/05-tenants.md` — audited endpoints, DTOs, FluentValidation rules, ErrorOr codes, authz
> 2. `docs/PRD.md` §3 Multi-Tenancy & Branding, §4 roles, §5 security/audit, §6 onboarding
> 3. `docs/Identity/reference/system-roles.md` — `tenants:Manage`, `tenants:View`
> 4. `docs/Authorization`, `docs/Identity/concepts/resource-arns.md`
> 5. `PROJECT.md` tenant-lookup contract; `GLOSSARY.md` (Academy = Tenant)
> 6. `docs/CachingArchitecture.md`, `docs/caching/CACHE-TREE.md`, `docs/caching/README.md`
>
> **Standards sources**
> 1. `GEMINI.md` — Clean Architecture, module isolation, implementation standards (validation/tests)
> 2. `docs/QueryArchitecture.md`, `docs/QueryRefactoringPlan.md` — CQRS query-service rules
> 3. `docs/FolderStructure.md`, `docs/CachingArchitecture.md`, caching docs, Authorization docs
> 4. `tests/ArchitectureTests/*` + Fowler smell baseline (judgement calls; repo standards override)

---

## Standards

1. **[HARD — GEMINI.md §Implementation Standards 4 / validation] Validators are never registered.**
   `Infrastructure/DependencyInjection.cs:43-48` adds `ValidationBehavior` but never calls `AddValidatorsFromAssembly(applicationAssembly)` (Courses/Payments/Identity/Library/Assessments all do). `CreateTenantCommandValidator` and `UpdateTenantCommandValidator` therefore never run: requests skip Name/Subdomain/URL/hex validation at the boundary (only domain `TenantBranding.Create` checks hex). `ListTenantsQuery` has no validator, so `page <= 0` produces negative `Skip` (`TenantQueryService.cs:33`) and a 500.
   **Latent bug when wiring:** `IsValidUrl()` (`AlphaZero.Shared/Application/FluentValidationExtension.cs:10`) rejects null/empty (verified with FluentValidation 12.1.1), while `LogoUrl`/`DarkModeLogoUrl`/`FaviconUrl` are optional (`CreateTenant.cs:37-39`, `UpdateTenant.cs:36-46`). Add `.When(x => !string.IsNullOrWhiteSpace(x))` or make the helper nullable-safe, and add validators for `Page`/`PerPage`.

2. **[HARD — QueryArchitecture.md Read Path] Query handlers bypass the query service.**
   `GetTenantQueryHandler` (`GetTenant.cs:21,25`) and `GetTenantBySubdomainQueryHandler` (`GetBySubdomain.cs:10,14`) inject `ITenantRepository`, load tracked aggregates and map inline; only `ListTenants` uses `ITenantQueryService` with `AsNoTracking()`. `QueryConventionTests.cs:77` only checks `HaveDependencyOn("IRepository")`, so `ITenantRepository` slips through. Move read projections into `ITenantQueryService`.

3. **[HARD — caching/consumer wiring] Branding cache eviction is dead plumbing.**
   `TenantBrandingUpdatedConsumer.cs:44-49` removes key `tenant:subdomain:{x}` and tag `tenant-branding:{x}`, but no code in `src/` reads or writes either (`CACHE-TREE.md:153` confirms no reader). The `IConsumer` half is also not registered by `TenantsModule.ConfigureModuleBus` (`TenantsModule.cs:40` scans only the Presentation assembly; consumer lives in Infrastructure) — it relies on `Program.cs`'s global scan — and no publisher sends `TenantBrandingUpdatedDomainEvent` to MassTransit (UoW publishes via MediatR `IPublisher`), so `Consume()` is unreachable. Wiring is only via MediatR `INotificationHandler`.

4. **[SMELL — Duplicated Code / Data Clumps] Branding rules and DTO mapping live in three places.**
   Hex/URL/max-length rules repeat in `CreateTenant.cs:23-39`, `UpdateTenant.cs:24-46`, `TenantBranding.cs:9,39-68`; five branding fields travel through both request DTOs, both commands and `TenantBranding.Create`. `TenantDto` mapping repeats at `GetTenant.cs:28-38`, `GetBySubdomain.cs:19-29`, `TenantQueryService.cs:35-45`. Consolidate with the query-service refactor and one branding input type.

5. **[SMELL — Speculative Generality] Dead domain surface.**
   `Tenant.UpdateBranding` returns `ErrorOr<Success>` with no failure path (`Tenant.cs:71-76`, dead check `UpdateTenant.cs:72-76`); `Suspend()`/`Activate()`, `TenantSuspendedDomainEvent`, `TenantStatus.Suspended/Deactivated` (`TenantStatus.cs:6-7`), `CreateWithId` + dev-only `TenantSeeder`, and the empty `IntegrationEvents` project have no callers/contract. Delete or expose via specified endpoints.

6. **[HARD — GEMINI.md test mandate] Test coverage misses half the contract.**
   No tests for `DeleteTenantCommandHandler`, `GetTenantQueryHandler`, `ListTenants`/`TenantQueryService`, FluentValidation validators, lookup cache headers, endpoint authorization, or module DI/consumer registration. `HttpTenantProviderTests`/`TenantConsumeFilterTests` test Shared types from the Tenants project. `TenantAggregateTests` skips `UpdateDetails`/`Suspend`/`Activate`.

7. **[MINOR — authz/robustness] Permission and edge-case gaps.**
   `tenants:View` (`system-roles.md:55`) is unused: all six endpoints require `tenants:Manage`, including reads (`GetTenantEndpoint.cs:30`, `ListTenantsEndpoint.cs:36`). `CreateTenantCommandHandler.cs:49-71` does check-then-insert uniqueness; no Tenants `IDbConstraintErrorMapper` exists, so a concurrent duplicate hits the unique index and returns 500 instead of `409 Tenant.SubdomainNotUnique`. `GetById(request.Id)` drops the cancellation token in Get/Update/Delete handlers.

---

## Spec

### (a) Missing / partial
1. **Validation contract unenforced.** `05-tenants.md` specifies 400 rules for Name, Subdomain, colors and URL lengths; none execute (Standards #1), and List pagination has no bounds so `Page <= 0` returns 500 outside the documented error table.
2. **No provisioning side effect for new tenants.** PRD §3: "*Instant provisioning of subdomains for new institutions*". `POST /tenants` only inserts a row and raises `TenantCreatedDomainEvent` (`Tenant.cs:44`); no handler/consumer exists in `src/`, so provisioning stops at the DB record. Clarify whether Identity/Courses provisioning is a follow-up.
3. **Read permission unused.** `system-roles.md:55` defines `tenants:View`, but reads require `tenants:Manage`.

### (b) Scope creep
1. `.IsValidUrl()` on optional branding URLs (`CreateTenant.cs:37-39`, `UpdateTenant.cs:36-46`) is not in the audit (only `MaximumLength(512)`), and rejects null/empty.
2. List search `Q` → `Search` (`ListTenantsEndpoint.cs:14,43`, `ListTenants.cs:9`) is not in the audit (`05-tenants.md:49-50` lists only Page/PerPage), and has no validation.
3. Unexposed lifecycle surface (`Suspend`/`Activate`, `TenantSuspendedDomainEvent`, `Deactivated`, `TenantSeeder`) is in no API contract.

### (c) Implemented but wrong / ambiguous
1. **Caching docs mismatch + stale edge cache.** `CACHE-TREE.md:144,153` says the consumer runs on both MediatR and bus and invalidates the branding lookup; no backend reader/writer exists, `Consume` is unreachable (Standards #3), and `LookupTenantEndpoint.cs:69` sets `s-maxage=86400` with no purge/versioning, so branding updates/deletes can stay stale at the edge for 24h.
2. **Optional URL fields would 400 once validators are wired.** `IsValidUrl` rejects null/empty, contradicting the audit's nullable optional fields (currently masked by unregistered validators).
3. **Update resets branding when fields are omitted.** `PUT /tenants/{Id}` with null branding calls `TenantBranding.Create(null, ...)`, resetting `PrimaryColor` to `#2563eb` and clearing logos/secondary (`UpdateTenant.cs:59-64`, `TenantBranding.cs:46`). Confirm whether PUT full-replacement is intended; otherwise name-only updates wipe branding.
4. **ARN/audit drift.** Audit references nonexistent `ResourceArn.ForRoot()` (code uses `AppUrn`, consistent with Payments/Courses); docs list Tenants service segment `tenants` while `ResourceArn.ForTenant` emits `tenant` (`ResourceArn.cs:99`). Verify scoped policies matching `az:tenants:*`.

---

## Summary

- **Standards axis: 7 findings** (4 hard: validators never registered, query handlers bypass query service, dead cache wiring, missing tests) — worst: **validators are never registered, so Name/Subdomain/URL/pagination validation never runs at the API boundary**.
- **Spec axis: 10 findings** (3 missing/partial, 3 scope creep, 4 implemented-wrong/ambiguous) — worst: **the audited validation contract is unenforced, and wiring the validators as written would 400 every request that omits optional branding URLs**.
