# 05: T1 — D4: Domain Immutability, Constraint Mapper, Disable 204 & Global Exception Handler

**What to build:** Enforce provider currency route identity immutability in the domain model, translate the 3 PostgreSQL constraints to `409 Conflict` `ErrorOr` codes through a single Infrastructure boundary (`SaveChangesOrErrorAsync` + DI-registered `IDbConstraintErrorMapper`), switch `DisableProviderCurrencyRouteEndpoint` to `EndpointWithoutRequest` returning `204 No Content` on empty body, and harden the existing `GlobalExceptionHandler` so no environment (including `Development`) falls through to `DeveloperExceptionPageMiddlewareImpl` or echoes stack traces / request headers / `Authorization`.

**Blocked by:** None (can start immediately).

**Status:** ready-for-agent

**Source of truth:** `/home/azero/Desktop/AlphaZeroLearningAcademy/.scratch/payments-slice-4/remediation-decisions.md` (§3 D4, §4.2, §5 T1, §8 #2)

## Primary File Paths
- `src/alphazero-api/AlphaZero.Shared/Presentation/Middlewares/GlobalExceptionHandler.cs`
- `src/alphazero-api/AlphaZero.API/Program.cs`
- `src/alphazero-api/AlphaZero.Shared/Infrastructure/UnitOfWork.cs`
- `src/alphazero-api/Modules/Payments/Domain/Providers/ProviderConfiguration.cs`
- `src/alphazero-api/Modules/Payments/Application/Settings/PaymentConfigurationCommands.cs`
- `src/alphazero-api/Modules/Payments/Infrastructure/Persistence/PaymentConfigurationRepository.cs`
- `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Providers/DisableProviderCurrencyRouteEndpoint.cs`
- `src/alphazero-api/Modules/Payments/Presentation/PaymentsModule.cs`
- Corresponding unit/integration tests in `tests/`

## Acceptance Criteria
- [ ] Duplicate provider account → `409 ProviderAccount.AlreadyExists` (via `SaveChangesOrErrorAsync` + `IDbConstraintErrorMapper`).
- [ ] Duplicate provider currency route → `409 ProviderCurrencyRoute.AlreadyExists` (race-safe).
- [ ] Changing route `PresentmentMode` / identity → `409 ProviderCurrencyRoute.IdentityImmutable` (enforced in domain model first, backed by constraint mapper).
- [ ] `POST /payments/provider-accounts/{Id}/routes/{RouteId}/disable` with empty body and no `Content-Type` → `204 No Content`.
- [ ] Forced unhandled exception under `Development` returns `500` RFC 7807 `ProblemDetails` + `traceId` with zero stack trace or `Authorization`/request header echo.
- [ ] Record exact runtime reason `GlobalExceptionHandler` fell through to `DeveloperExceptionPageMiddlewareImpl` (§8 #2).
- [ ] Handlers never catch `NpgsqlException` directly; unmapped DB exceptions bubble to `GlobalExceptionHandler`.
- [ ] Zero DB migrations; zero secrets logged; do NOT touch `POST /identity/auth/register-student`.
- [ ] Drive `/tdd` red-green slices; run targeted unit/integration tests verifying all 5 scenarios above.
