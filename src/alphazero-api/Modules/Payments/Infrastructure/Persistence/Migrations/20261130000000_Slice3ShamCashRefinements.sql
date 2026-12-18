-- Slice 3 additive ShamCash & unapplied-funds schema refinements (ADR-0011, ADR-0013).
-- Executed idempotently via PaymentsSqlMigrationRunner under payments_migration role.

ALTER TABLE "Payments"."PaymentReviewCases"
    ADD COLUMN IF NOT EXISTS "ResolutionProviderTransactionId" uuid REFERENCES "Payments"."ProviderTransactions"("Id") ON DELETE RESTRICT;

CREATE UNIQUE INDEX IF NOT EXISTS "UQ_PaymentReviewCases_ResolutionProviderTransactionId"
    ON "Payments"."PaymentReviewCases" ("ResolutionProviderTransactionId")
    WHERE "ResolutionProviderTransactionId" IS NOT NULL;

CREATE INDEX IF NOT EXISTS "IX_PaymentReviewCases_ResolutionProviderTransactionId"
    ON "Payments"."PaymentReviewCases" ("ResolutionProviderTransactionId")
    WHERE "ResolutionProviderTransactionId" IS NOT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'CK_PaymentReviewCases_ResolutionProviderTransaction'
          AND conrelid = '"Payments"."PaymentReviewCases"'::regclass
    ) THEN
        ALTER TABLE "Payments"."PaymentReviewCases"
            ADD CONSTRAINT "CK_PaymentReviewCases_ResolutionProviderTransaction"
            CHECK ("Type" = 'UnappliedReturn' OR "ResolutionProviderTransactionId" IS NULL);
    END IF;
END
$$;

CREATE OR REPLACE FUNCTION "Payments".validate_review_case_insert() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
BEGIN
    IF NEW."Status" <> 'Open' OR NEW."ApprovedByUserId" IS NOT NULL OR NEW."ResolvedAt" IS NOT NULL OR
       NEW."Resolution" IS NOT NULL OR NEW."ResolutionProviderTransactionId" IS NOT NULL THEN
        RAISE EXCEPTION 'PaymentReviewCases must be created Open' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION "Payments".guard_review_case() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Payment review cases cannot be deleted' USING ERRCODE = '55000'; END IF;
    IF (NEW."Id", NEW."TenantId", NEW."ProviderAccountId", NEW."PayableAccountId", NEW."CheckoutSessionId", NEW."PurchaseId", NEW."Amount", NEW."Currency", NEW."SourceAccountId", NEW."DestinationSnapshot", NEW."ReasonCode", NEW."RevokeAccess", NEW."Type", NEW."OpenedByUserId", NEW."ProviderSupportReference", NEW."EvidenceReference", NEW."CreatedAt") IS DISTINCT FROM
       (OLD."Id", OLD."TenantId", OLD."ProviderAccountId", OLD."PayableAccountId", OLD."CheckoutSessionId", OLD."PurchaseId", OLD."Amount", OLD."Currency", OLD."SourceAccountId", OLD."DestinationSnapshot", OLD."ReasonCode", OLD."RevokeAccess", OLD."Type", OLD."OpenedByUserId", OLD."ProviderSupportReference", OLD."EvidenceReference", OLD."CreatedAt") OR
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

CREATE OR REPLACE FUNCTION "Payments".guard_ledger_entry_reference() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
DECLARE tx record; source record; account record; review record; purchase record; refund record; dispute record;
BEGIN
    IF NEW."Type" IN ('Capture', 'RefundReversal', 'DisputeLoss', 'DisputeWon', 'UnappliedReceipt', 'ApplyUnappliedFunds', 'ReturnUnappliedFunds', 'ProviderPayout') THEN
        SELECT t."ProviderAccountId", t."Currency", t."Amount", t."Type", t."Direction", t."OccurredAt"
          INTO tx FROM "Payments"."ProviderTransactions" t WHERE t."Id" = NEW."ProviderTransactionId";
        IF tx."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" THEN RAISE EXCEPTION 'Ledger entry provider transaction must use the same ProviderAccount' USING ERRCODE = '23514'; END IF;
        IF NEW."EffectiveAt" IS DISTINCT FROM tx."OccurredAt" THEN RAISE EXCEPTION 'EffectiveAt must preserve the provider movement time' USING ERRCODE = '23514'; END IF;
        IF (NEW."Type" = 'Capture' AND (tx."Direction" <> 'Incoming' OR tx."Type" <> 'Capture')) OR
           (NEW."Type" IN ('UnappliedReceipt', 'ApplyUnappliedFunds') AND (tx."Direction" <> 'Incoming' OR tx."Type" NOT IN ('Capture', 'Transfer'))) OR
           (NEW."Type" IN ('RefundReversal', 'ReturnUnappliedFunds') AND (tx."Direction" <> 'Outgoing' OR tx."Type" NOT IN ('Refund', 'Transfer'))) OR
           (NEW."Type" = 'DisputeLoss' AND (tx."Direction" <> 'Outgoing' OR tx."Type" <> 'DisputeWithdrawal')) OR
           (NEW."Type" = 'DisputeWon' AND (tx."Direction" <> 'Incoming' OR tx."Type" <> 'DisputeReinstatement')) OR
           (NEW."Type" = 'ProviderPayout' AND (tx."Direction" <> 'Outgoing' OR tx."Type" <> 'Payout')) THEN
            RAISE EXCEPTION 'Ledger entry type does not match ProviderTransaction direction' USING ERRCODE = '23514';
        END IF;
        IF NEW."Type" IN ('Capture', 'RefundReversal', 'DisputeLoss', 'DisputeWon', 'ApplyUnappliedFunds') THEN
            SELECT p."TenantId", p."ProviderAccountId", p."ProviderTransactionId", p."SettlementCurrency", p."SettlementAmount"
              INTO purchase FROM "Payments"."Purchases" p WHERE p."Id" = NEW."PurchaseId";
            IF purchase."TenantId" IS DISTINCT FROM NEW."TenantId" OR purchase."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR purchase."SettlementCurrency" IS DISTINCT FROM tx."Currency" THEN
                RAISE EXCEPTION 'Ledger movement tenant/provider/currency must match its Purchase' USING ERRCODE = '23514';
            END IF;
            IF NEW."Type" = 'Capture' AND (purchase."ProviderTransactionId" IS DISTINCT FROM NEW."ProviderTransactionId" OR purchase."SettlementAmount" <> tx."Amount") THEN
                RAISE EXCEPTION 'Capture must match the Purchase funding movement' USING ERRCODE = '23514';
            END IF;
            IF NEW."Type" = 'RefundReversal' THEN
                SELECT r."PurchaseId", r."TenantId", r."ProviderAccountId", r."ProviderTransactionId", r."Amount", r."Currency", r."Status"
                  INTO refund FROM "Payments"."Refunds" r WHERE r."Id" = NEW."RefundId";
                IF refund."PurchaseId" IS DISTINCT FROM NEW."PurchaseId" OR refund."TenantId" IS DISTINCT FROM NEW."TenantId" OR
                   refund."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR refund."ProviderTransactionId" IS DISTINCT FROM NEW."ProviderTransactionId" OR
                   refund."Currency" IS DISTINCT FROM tx."Currency" OR refund."Amount" <> tx."Amount" OR refund."Status" <> 'Succeeded' THEN
                    RAISE EXCEPTION 'Refund reversal must match its succeeded Refund movement' USING ERRCODE = '23514';
                END IF;
            END IF;
            IF NEW."Type" IN ('DisputeLoss', 'DisputeWon') THEN
                SELECT d."PurchaseId", d."TenantId", d."ProviderAccountId", d."Amount", d."Currency"
                  INTO dispute FROM "Payments"."Disputes" d WHERE d."Id" = NEW."DisputeId";
                IF dispute."PurchaseId" IS DISTINCT FROM NEW."PurchaseId" OR dispute."TenantId" IS DISTINCT FROM NEW."TenantId" OR
                   dispute."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR dispute."Currency" IS DISTINCT FROM tx."Currency" OR dispute."Amount" <> tx."Amount" THEN
                    RAISE EXCEPTION 'Dispute movement must match its Dispute facts' USING ERRCODE = '23514';
                END IF;
            END IF;
        END IF;
        IF NEW."Type" IN ('ApplyUnappliedFunds', 'ReturnUnappliedFunds') THEN
            SELECT c."ProviderAccountId", c."ProviderTransactionId", c."ResolutionProviderTransactionId", c."Amount", c."Currency", c."Type", c."Status"
              INTO review FROM "Payments"."PaymentReviewCases" c WHERE c."Id" = NEW."PaymentReviewCaseId";
            IF review."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR review."Currency" IS DISTINCT FROM tx."Currency" OR review."Status" <> 'Resolved' THEN
                RAISE EXCEPTION 'Unapplied-funds movement must match its resolved review case' USING ERRCODE = '23514';
            END IF;
            IF NEW."Type" = 'ApplyUnappliedFunds' THEN
                IF review."Type" <> 'ApplyUnappliedFunds' OR review."ProviderTransactionId" IS DISTINCT FROM NEW."ProviderTransactionId" OR
                   tx."Amount" < review."Amount" OR purchase."ProviderTransactionId" IS DISTINCT FROM NEW."ProviderTransactionId" OR
                   purchase."SettlementAmount" <> review."Amount" THEN
                    RAISE EXCEPTION 'Unapplied-funds movement must match its resolved review case' USING ERRCODE = '23514';
                END IF;
            ELSIF NEW."Type" = 'ReturnUnappliedFunds' THEN
                IF review."Type" <> 'UnappliedReturn' OR review."ProviderTransactionId" IS NULL OR
                   review."ResolutionProviderTransactionId" IS DISTINCT FROM NEW."ProviderTransactionId" OR tx."Amount" <> review."Amount" THEN
                    RAISE EXCEPTION 'Unapplied-funds movement must match its resolved review case' USING ERRCODE = '23514';
                END IF;
            END IF;
        END IF;
    END IF;
    IF NEW."Type" = 'Settlement' THEN
        SELECT s."TenantId", s."ProviderAccountId", s."PaymentReviewCaseId", s."PayableAccountId", s."SourceAccountId", s."ProviderTransactionId", s."Amount", s."Currency"
          INTO source FROM "Payments"."Settlements" s WHERE s."Id" = NEW."SettlementId";
        IF source."TenantId" IS DISTINCT FROM NEW."TenantId" OR source."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR source."PaymentReviewCaseId" IS DISTINCT FROM NEW."PaymentReviewCaseId" THEN
            RAISE EXCEPTION 'Settlement entry header must match its immutable Settlement row' USING ERRCODE = '23514';
        END IF;
        SELECT c."Type", c."Status", c."Amount", c."Currency", c."PayableAccountId", c."SourceAccountId"
          INTO review FROM "Payments"."PaymentReviewCases" c WHERE c."Id" = NEW."PaymentReviewCaseId";
        IF review."Type" <> 'Settlement' OR review."Status" <> 'Resolved' OR review."Amount" <> source."Amount" OR review."Currency" <> source."Currency" OR
           review."PayableAccountId" IS DISTINCT FROM source."PayableAccountId" OR review."SourceAccountId" IS DISTINCT FROM source."SourceAccountId" THEN
            RAISE EXCEPTION 'Settlement ledger entry must resolve its approved review intent exactly' USING ERRCODE = '23514';
        END IF;
        IF NEW."EffectiveAt" IS NOT NULL THEN RAISE EXCEPTION 'Settlement EffectiveAt must be NULL' USING ERRCODE = '23514'; END IF;
        IF EXISTS (SELECT 1 FROM "Payments"."LedgerAccounts" a WHERE a."Id" = source."PayableAccountId" AND (a."Role" <> 'AcademyPayable' OR a."TenantId" IS DISTINCT FROM source."TenantId" OR a."ProviderAccountId" IS DISTINCT FROM source."ProviderAccountId" OR a."Currency" <> source."Currency")) THEN
            RAISE EXCEPTION 'Settlement payable account does not match tenant/provider/currency' USING ERRCODE = '23514';
        END IF;
        SELECT a."Role", a."TenantId", a."ProviderAccountId", a."Currency" INTO account FROM "Payments"."LedgerAccounts" a WHERE a."Id" = source."SourceAccountId";
        IF account."Currency" <> source."Currency" OR NOT ((account."Role" = 'ProviderAsset' AND account."ProviderAccountId" = source."ProviderAccountId" AND account."TenantId" IS NULL) OR (account."Role" IN ('Bank', 'Cash') AND account."ProviderAccountId" IS NULL AND account."TenantId" IS NULL)) THEN
            RAISE EXCEPTION 'Settlement source must be a same-currency provider asset or Bank/Cash account' USING ERRCODE = '23514';
        END IF;
        IF source."ProviderTransactionId" IS DISTINCT FROM (SELECT p."ProviderTransactionId" FROM "Payments"."PaymentReviewCases" p WHERE p."Id" = source."PaymentReviewCaseId") THEN
            RAISE EXCEPTION 'Settlement ProviderTransaction must match approved review evidence' USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION "Payments".validate_purchase_references() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
DECLARE session_row record; price_row record; route_row record; movement record; has_apply_case boolean := false;
BEGIN
    IF NEW."Status" <> 'Paid' OR NEW."RefundedAt" IS NOT NULL THEN
        RAISE EXCEPTION 'Purchases must be created Paid without a RefundedAt timestamp' USING ERRCODE = '23514';
    END IF;
    SELECT s."TenantId", s."UserId", s."ProductId", s."PriceId", s."ProviderCurrencyRouteId"
      INTO session_row FROM "Payments"."CheckoutSessions" s WHERE s."Id" = NEW."CheckoutSessionId";
    SELECT p."TenantId", p."ProductId", p."Amount", p."Currency" INTO price_row
      FROM "Payments"."Prices" p WHERE p."Id" = NEW."PriceId";
    SELECT r."ProviderAccountId", r."IntegrationCurrency", r."SettlementCurrency", r."PresentmentMode"
      INTO route_row FROM "Payments"."ProviderCurrencyRoutes" r WHERE r."Id" = session_row."ProviderCurrencyRouteId";
    SELECT t."ProviderAccountId", t."Type", t."Direction", t."Amount", t."Currency", t."FeeAmount", t."ExternalPaymentId", t."ExternalTransactionId"
      INTO movement FROM "Payments"."ProviderTransactions" t WHERE t."Id" = NEW."ProviderTransactionId";
    SELECT EXISTS (
        SELECT 1 FROM "Payments"."PaymentReviewCases" c
        WHERE c."ProviderTransactionId" = NEW."ProviderTransactionId"
          AND c."ProviderAccountId" = NEW."ProviderAccountId"
          AND c."Currency" = NEW."SettlementCurrency"
          AND c."Type" = 'ApplyUnappliedFunds'
          AND c."Status" IN ('Approved', 'Resolved')
          AND c."Amount" = NEW."SettlementAmount"
          AND (c."CheckoutSessionId" IS NULL OR c."CheckoutSessionId" = NEW."CheckoutSessionId")
    ) INTO has_apply_case;
    IF session_row."TenantId" IS DISTINCT FROM NEW."TenantId" OR session_row."UserId" IS DISTINCT FROM NEW."UserId" OR
       session_row."ProductId" IS DISTINCT FROM NEW."ProductId" OR session_row."PriceId" IS DISTINCT FROM NEW."PriceId" OR
       price_row."TenantId" IS DISTINCT FROM NEW."TenantId" OR price_row."ProductId" IS DISTINCT FROM NEW."ProductId" OR
       route_row."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR movement."ProviderAccountId" IS DISTINCT FROM NEW."ProviderAccountId" OR
       movement."Direction" <> 'Incoming' OR
       (has_apply_case AND (movement."Type" NOT IN ('Capture', 'Transfer') OR NEW."SettlementAmount" > movement."Amount")) OR
       (NOT has_apply_case AND (movement."Type" <> 'Capture' OR NEW."SettlementAmount" <> movement."Amount")) OR
       price_row."Amount" <> NEW."SettlementAmount" OR price_row."Currency" <> route_row."IntegrationCurrency" OR
       route_row."IntegrationCurrency" <> route_row."SettlementCurrency" OR NEW."SettlementCurrency" <> movement."Currency" OR
       NEW."ProviderFee" <> movement."FeeAmount" OR
       NEW."ExternalPaymentId" IS DISTINCT FROM COALESCE(movement."ExternalPaymentId", movement."ExternalTransactionId") OR
       (route_row."PresentmentMode" = 'Exact' AND (NEW."PresentmentAmount" <> price_row."Amount" OR NEW."PresentmentCurrency" <> price_row."Currency")) THEN
        RAISE EXCEPTION 'Purchase facts do not match the locked checkout, route, Price, and capture movement' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

INSERT INTO "Payments"."__PaymentsMigrationHistory" ("MigrationId", "ProductVersion")
VALUES ('20261130000000_Slice3ShamCashRefinements', 'PostgreSQL-SQL-2')
ON CONFLICT ("MigrationId") DO NOTHING;
