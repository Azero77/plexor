-- Slice 3 additive target-intent persistence for wholly unmatched ApplyUnappliedFunds review cases.
-- Executed idempotently via PaymentsSqlMigrationRunner under payments_migration role.

ALTER TABLE "Payments"."PaymentReviewCases"
    ADD COLUMN IF NOT EXISTS "TargetUserId" uuid,
    ADD COLUMN IF NOT EXISTS "TargetProductId" uuid REFERENCES "Payments"."Products"("Id") ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS "TargetPriceId" uuid REFERENCES "Payments"."Prices"("Id") ON DELETE RESTRICT,
    ADD COLUMN IF NOT EXISTS "TargetProviderCurrencyRouteId" uuid REFERENCES "Payments"."ProviderCurrencyRoutes"("Id") ON DELETE RESTRICT;

CREATE INDEX IF NOT EXISTS "IX_PaymentReviewCases_TargetProductId"
    ON "Payments"."PaymentReviewCases" ("TargetProductId")
    WHERE "TargetProductId" IS NOT NULL;

CREATE INDEX IF NOT EXISTS "IX_PaymentReviewCases_TargetPriceId"
    ON "Payments"."PaymentReviewCases" ("TargetPriceId")
    WHERE "TargetPriceId" IS NOT NULL;

CREATE INDEX IF NOT EXISTS "IX_PaymentReviewCases_TargetProviderCurrencyRouteId"
    ON "Payments"."PaymentReviewCases" ("TargetProviderCurrencyRouteId")
    WHERE "TargetProviderCurrencyRouteId" IS NOT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'CK_PaymentReviewCases_ApplyUnappliedTargetIntent'
          AND conrelid = '"Payments"."PaymentReviewCases"'::regclass
    ) THEN
        ALTER TABLE "Payments"."PaymentReviewCases"
            ADD CONSTRAINT "CK_PaymentReviewCases_ApplyUnappliedTargetIntent"
            CHECK (
                ("Type" = 'ApplyUnappliedFunds' AND (
                    ("CheckoutSessionId" IS NOT NULL AND "TargetUserId" IS NULL AND "TargetProductId" IS NULL AND "TargetPriceId" IS NULL AND "TargetProviderCurrencyRouteId" IS NULL)
                    OR
                    ("CheckoutSessionId" IS NULL AND "TenantId" IS NOT NULL AND "TargetUserId" IS NOT NULL AND "TargetProductId" IS NOT NULL AND "TargetPriceId" IS NOT NULL AND "TargetProviderCurrencyRouteId" IS NOT NULL)
                ))
                OR
                ("Type" <> 'ApplyUnappliedFunds' AND "TargetUserId" IS NULL AND "TargetProductId" IS NULL AND "TargetPriceId" IS NULL AND "TargetProviderCurrencyRouteId" IS NULL)
            );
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
        NEW."EvidenceReference", NEW."CreatedAt") IS DISTINCT FROM
       (OLD."Id", OLD."TenantId", OLD."ProviderAccountId", OLD."PayableAccountId", OLD."CheckoutSessionId",
        OLD."TargetUserId", OLD."TargetProductId", OLD."TargetPriceId", OLD."TargetProviderCurrencyRouteId",
        OLD."PurchaseId", OLD."Amount", OLD."Currency", OLD."SourceAccountId", OLD."DestinationSnapshot",
        OLD."ReasonCode", OLD."RevokeAccess", OLD."Type", OLD."OpenedByUserId", OLD."ProviderSupportReference",
        OLD."EvidenceReference", OLD."CreatedAt") OR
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
VALUES ('20261130010000_Slice3ApplyUnappliedTargetIntent', 'PostgreSQL-SQL-3')
ON CONFLICT ("MigrationId") DO NOTHING;
