-- Slice 5 additive schema refinements for operations, reporting, settlements, manual corrections, and webhook archive.
-- Executed idempotently via PaymentsSqlMigrationRunner under payments_migration role.

-- 1. Guarantee single-use outgoing provider movement linkage for manual Settlements.
CREATE UNIQUE INDEX IF NOT EXISTS "UQ_Settlements_ProviderTransactionId"
    ON "Payments"."Settlements" ("ProviderTransactionId")
    WHERE "ProviderTransactionId" IS NOT NULL;

-- 2. Enforce hold ordering (DisputeHoldDays >= ShortHoldDays) on route defaults.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'CK_ProviderCurrencyRoutes_HoldOrder'
          AND conrelid = '"Payments"."ProviderCurrencyRoutes"'::regclass
    ) THEN
        ALTER TABLE "Payments"."ProviderCurrencyRoutes"
            ADD CONSTRAINT "CK_ProviderCurrencyRoutes_HoldOrder"
            CHECK ("DisputeHoldDays" >= "ShortHoldDays");
    END IF;
END
$$;

-- 3. Enforce effective hold ordering on Academy risk overrides alongside strengthening route defaults.
CREATE OR REPLACE FUNCTION "Payments".guard_risk_override() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
DECLARE defaults record;
BEGIN
    SELECT "ShortHoldDays", "ReserveRate", "DisputeHoldDays"
      INTO defaults
      FROM "Payments"."ProviderCurrencyRoutes"
     WHERE "Id" = NEW."ProviderCurrencyRouteId";
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Risk override route does not exist' USING ERRCODE = '23503';
    END IF;
    IF (NEW."ShortHoldDays" IS NOT NULL AND NEW."ShortHoldDays" < defaults."ShortHoldDays") OR
       (NEW."ReserveRate" IS NOT NULL AND NEW."ReserveRate" < defaults."ReserveRate") OR
       (NEW."DisputeHoldDays" IS NOT NULL AND NEW."DisputeHoldDays" < defaults."DisputeHoldDays") THEN
        RAISE EXCEPTION 'Academy risk overrides may only strengthen route defaults' USING ERRCODE = '23514';
    END IF;
    IF COALESCE(NEW."DisputeHoldDays", defaults."DisputeHoldDays") < COALESCE(NEW."ShortHoldDays", defaults."ShortHoldDays") THEN
        RAISE EXCEPTION 'Effective DisputeHoldDays must be greater than or equal to effective ShortHoldDays' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

-- 4. Track pre-scrub RawContentHash on WebhookEventPayloads and keep it immutable once set.
ALTER TABLE "Payments"."WebhookEventPayloads"
    ADD COLUMN IF NOT EXISTS "RawContentHash" varchar(64);

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'CK_WebhookEventPayloads_RawContentHash'
          AND conrelid = '"Payments"."WebhookEventPayloads"'::regclass
    ) THEN
        ALTER TABLE "Payments"."WebhookEventPayloads"
            ADD CONSTRAINT "CK_WebhookEventPayloads_RawContentHash"
            CHECK ("RawContentHash" IS NULL OR "RawContentHash" ~ '^[0-9a-f]{64}$');
    END IF;
END
$$;

CREATE OR REPLACE FUNCTION "Payments".guard_webhook_payload() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
DECLARE redact_allowed boolean := COALESCE(current_setting('payments.allow_pii_redaction', true), 'false') = 'true';
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Webhook payload manifests cannot be deleted' USING ERRCODE = '55000'; END IF;
    IF NEW."EventId" IS DISTINCT FROM OLD."EventId" THEN RAISE EXCEPTION 'Webhook payload EventId is immutable' USING ERRCODE = '55000'; END IF;
    IF OLD."ArchiveObjectKey" IS NOT NULL AND NEW."ArchiveObjectKey" IS DISTINCT FROM OLD."ArchiveObjectKey" AND NOT (redact_allowed AND NEW."ArchiveState" = 'Redacted') THEN RAISE EXCEPTION 'Archive object key is set once' USING ERRCODE = '55000'; END IF;
    IF OLD."ContentHash" IS NOT NULL AND NEW."ContentHash" IS DISTINCT FROM OLD."ContentHash" AND NOT (redact_allowed AND NEW."ArchiveState" = 'Redacted') THEN RAISE EXCEPTION 'Archive content hash is set once' USING ERRCODE = '55000'; END IF;
    IF OLD."RawContentHash" IS NOT NULL AND NEW."RawContentHash" IS DISTINCT FROM OLD."RawContentHash" THEN RAISE EXCEPTION 'Archive raw content hash is set once' USING ERRCODE = '55000'; END IF;
    IF NEW."ArchiveState" = 'Redacted' AND current_user = 'payments_migration' AND redact_allowed AND NEW."RedactedAt" IS NOT NULL AND
       NEW."Payload" IS NOT DISTINCT FROM "Payments".redact_sensitive_jsonb(OLD."Payload") AND
       NEW."EventId" = OLD."EventId" AND NEW."ArchiveObjectKey" IS NOT DISTINCT FROM OLD."ArchiveObjectKey" AND
       NEW."ContentHash" IS NOT DISTINCT FROM OLD."ContentHash" AND NEW."RawContentHash" IS NOT DISTINCT FROM OLD."RawContentHash" AND
       NEW."ArchivedAt" IS NOT DISTINCT FROM OLD."ArchivedAt" AND
       NEW."LastArchiveAttemptAt" IS NOT DISTINCT FROM OLD."LastArchiveAttemptAt" THEN RETURN NEW; END IF;
    IF (OLD."ArchiveState" = 'Hot' AND NEW."ArchiveState" = 'Uploading' AND NEW."Payload" IS NOT DISTINCT FROM OLD."Payload") OR
       (OLD."ArchiveState" = 'Uploading' AND NEW."ArchiveState" = 'Archived' AND NEW."Payload" IS NULL AND NEW."ArchiveObjectKey" IS NOT NULL AND NEW."ContentHash" IS NOT NULL AND NEW."ArchivedAt" IS NOT NULL) OR
       (OLD."ArchiveState" = 'Uploading' AND NEW."ArchiveState" = 'Hot' AND NEW."Payload" IS NOT NULL) OR
       (OLD."ArchiveState" = 'Uploading' AND NEW."ArchiveState" = 'Uploading' AND NEW."Payload" IS NOT DISTINCT FROM OLD."Payload" AND NEW."LastArchiveAttemptAt" IS NOT NULL) THEN RETURN NEW; END IF;
    RAISE EXCEPTION 'Invalid webhook payload archive lifecycle transition' USING ERRCODE = '55000';
END;
$$;

-- 5. Add immutable AdjustmentLines jsonb for ManualCorrection review cases.
ALTER TABLE "Payments"."PaymentReviewCases"
    ADD COLUMN IF NOT EXISTS "AdjustmentLines" jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'CK_PaymentReviewCases_AdjustmentLines'
          AND conrelid = '"Payments"."PaymentReviewCases"'::regclass
    ) THEN
        ALTER TABLE "Payments"."PaymentReviewCases"
            ADD CONSTRAINT "CK_PaymentReviewCases_AdjustmentLines"
            CHECK (("Type" = 'ManualCorrection') = ("AdjustmentLines" IS NOT NULL));
    END IF;
END
$$;

CREATE OR REPLACE FUNCTION "Payments".guard_review_case() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Payment review cases cannot be deleted' USING ERRCODE = '55000'; END IF;
    IF (NEW."Id", NEW."TenantId", NEW."ProviderAccountId", NEW."PayableAccountId", NEW."CheckoutSessionId",
        NEW."TargetUserId", NEW."TargetProductId", NEW."TargetPriceId", NEW."TargetProviderCurrencyRouteId",
        NEW."PurchaseId", NEW."Amount", NEW."Currency", NEW."SourceAccountId", NEW."DestinationSnapshot",
        NEW."ReasonCode", NEW."RevokeAccess", NEW."Type", NEW."OpenedByUserId", NEW."ProviderSupportReference",
        NEW."EvidenceReference", NEW."AdjustmentLines", NEW."CreatedAt") IS DISTINCT FROM
       (OLD."Id", OLD."TenantId", OLD."ProviderAccountId", OLD."PayableAccountId", OLD."CheckoutSessionId",
        OLD."TargetUserId", OLD."TargetProductId", OLD."TargetPriceId", OLD."TargetProviderCurrencyRouteId",
        OLD."PurchaseId", OLD."Amount", OLD."Currency", OLD."SourceAccountId", OLD."DestinationSnapshot",
        OLD."ReasonCode", OLD."RevokeAccess", OLD."Type", OLD."OpenedByUserId", OLD."ProviderSupportReference",
        OLD."EvidenceReference", OLD."AdjustmentLines", OLD."CreatedAt") OR
       (NEW."ProviderTransactionId" IS DISTINCT FROM OLD."ProviderTransactionId" AND NOT
           (OLD."Status" = 'Approved' AND NEW."Status" = 'Resolved' AND OLD."ProviderTransactionId" IS NULL AND
            OLD."Type" IN ('ProviderReversal', 'Settlement'))) OR
       (NEW."ResolutionProviderTransactionId" IS DISTINCT FROM OLD."ResolutionProviderTransactionId" AND NOT
           (OLD."Status" = 'Approved' AND NEW."Status" = 'Resolved' AND OLD."Type" = 'UnappliedReturn' AND
            OLD."ResolutionProviderTransactionId" IS NULL AND NEW."ResolutionProviderTransactionId" IS NOT NULL)) THEN
        RAISE EXCEPTION 'Payment review intent and evidence are immutable' USING ERRCODE = '55000';
    END IF;
    IF OLD."Status" = 'Open' AND NEW."Status" IN ('Approved', 'Rejected') AND NEW."ApprovedByUserId" IS NOT NULL AND NEW."ApprovedByUserId" <> OLD."OpenedByUserId" AND NEW."ResolvedAt" IS NULL THEN RETURN NEW; END IF;
    IF OLD."Status" = 'Approved' AND NEW."Status" = 'Resolved' AND NEW."ApprovedByUserId" = OLD."ApprovedByUserId" AND NEW."ResolvedAt" IS NOT NULL AND NEW."Resolution" IS NOT NULL AND
       (OLD."Type" <> 'UnappliedReturn' OR NEW."ResolutionProviderTransactionId" IS NOT NULL) THEN RETURN NEW; END IF;
    RAISE EXCEPTION 'Invalid PaymentReviewCase transition' USING ERRCODE = '55000';
END;
$$;

INSERT INTO "Payments"."__PaymentsMigrationHistory" ("MigrationId", "ProductVersion")
VALUES ('20261223000000_Slice5OperationsAndReporting', 'PostgreSQL-SQL-5')
ON CONFLICT ("MigrationId") DO NOTHING;
