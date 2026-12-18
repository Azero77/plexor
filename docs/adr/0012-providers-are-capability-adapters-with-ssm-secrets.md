# Payment providers are capability adapters partitioning the Ledger, with secrets resolved from AWS SSM

**Status:** accepted (2026-11-29)

## Context

Stripe and ShamCash have asymmetric capabilities: ShamCash has no ordinary refund API, no dispute lifecycle, exact-only SYP/USD currency routes, and a strict 6 req/min per-account read budget. Meanwhile, the Payments architecture plans used generic "KeyVault" terminology, whereas AlphaZero runs on AWS infrastructure (`AWSSDK.SimpleSystemsManagement`) and configuration/UserSecrets locally.

## Decision

Providers register by immutable machine name (`stripe`, `sham-cash`) behind capability-specific ports (`IProviderCapabilityRegistry`, `ICheckoutProvider`, `IProviderEventNormalizer`, `IProviderReconciler`, and future `IRefundProvider`) so missing capabilities fail before creating financial intent, while Ledger accounts and analytics partition strictly by `(ProviderAccountId, Currency)`. Stored `CredentialSecretName`, `WebhookSecretName`, and note-HMAC secret names resolve via `IPaymentSecretResolver` using AWS SSM Parameter Store (`WithDecryption = true`, short-TTL cache with forced bypass on `401`/signature failure) in non-Development environments and `IConfiguration` in Development/tests.

## Consequences

- ShamCash never emulates disputes or automatic refunds; enabled `PaymentProviders` rows without matching code adapters abort host startup after migrations.
- Configuring an enabled currency route transactionally ensures its structural `LedgerAccounts` (`ProviderAsset`, `PlatformRevenue`, `ProviderFees`, `UnappliedFunds`).
- Secret values never enter database rows, logs, errors, or audit payloads, and credentials can rotate without restarting the host.
