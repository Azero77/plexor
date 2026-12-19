-- Slice 4 additive Stripe schema refinements (ADR-0014).
-- Executed idempotently via PaymentsSqlMigrationRunner under payments_migration role.

INSERT INTO "Payments"."Currencies" ("Code", "Exponent", "Name") VALUES
    ('BIF', 0, 'Burundian Franc'),
    ('CLP', 0, 'Chilean Peso'),
    ('DJF', 0, 'Djiboutian Franc'),
    ('GNF', 0, 'Guinean Franc'),
    ('ISK', 0, 'Iceland Krona'),
    ('JPY', 0, 'Yen'),
    ('KMF', 0, 'Comorian Franc'),
    ('KRW', 0, 'South Korean Won'),
    ('MGA', 0, 'Malagasy Ariary'),
    ('PYG', 0, 'Paraguayan Guarani'),
    ('RWF', 0, 'Rwandan Franc'),
    ('UGX', 0, 'Ugandan Shilling'),
    ('VND', 0, 'Vietnamese Dong'),
    ('VUV', 0, 'Vanuatu Vatu'),
    ('XAF', 0, 'CFA Franc BEAC'),
    ('XOF', 0, 'CFA Franc BCEAO'),
    ('XPF', 0, 'CFP Franc'),
    ('BHD', 3, 'Bahraini Dinar'),
    ('IQD', 3, 'Iraqi Dinar'),
    ('JOD', 3, 'Jordanian Dinar'),
    ('KWD', 3, 'Kuwaiti Dinar'),
    ('LYD', 3, 'Libyan Dinar'),
    ('OMR', 3, 'Omani Rial'),
    ('TND', 3, 'Tunisian Dinar'),
    ('AED', 2, 'UAE Dirham'),
    ('AFN', 2, 'Afghan Afghani'),
    ('ALL', 2, 'Albanian Lek'),
    ('AMD', 2, 'Armenian Dram'),
    ('ANG', 2, 'Netherlands Antillean Guilder'),
    ('AOA', 2, 'Angolan Kwanza'),
    ('ARS', 2, 'Argentine Peso'),
    ('AUD', 2, 'Australian Dollar'),
    ('AWG', 2, 'Aruban Florin'),
    ('AZN', 2, 'Azerbaijani Manat'),
    ('BAM', 2, 'Bosnia-Herzegovina Convertible Mark'),
    ('BBD', 2, 'Barbadian Dollar'),
    ('BDT', 2, 'Bangladeshi Taka'),
    ('BGN', 2, 'Bulgarian Lev'),
    ('BMD', 2, 'Bermudian Dollar'),
    ('BND', 2, 'Brunei Dollar'),
    ('BOB', 2, 'Bolivian Boliviano'),
    ('BRL', 2, 'Brazilian Real'),
    ('BSD', 2, 'Bahamian Dollar'),
    ('BWP', 2, 'Botswana Pula'),
    ('BYN', 2, 'Belarusian Ruble'),
    ('BZD', 2, 'Belize Dollar'),
    ('CAD', 2, 'Canadian Dollar'),
    ('CDF', 2, 'Congolese Franc'),
    ('CHF', 2, 'Swiss Franc'),
    ('CNY', 2, 'Chinese Yuan'),
    ('COP', 2, 'Colombian Peso'),
    ('CRC', 2, 'Costa Rican Colon'),
    ('CVE', 2, 'Cape Verdean Escudo'),
    ('CZK', 2, 'Czech Koruna'),
    ('DKK', 2, 'Danish Krone'),
    ('DOP', 2, 'Dominican Peso'),
    ('DZD', 2, 'Algerian Dinar'),
    ('EGP', 2, 'Egyptian Pound'),
    ('ETB', 2, 'Ethiopian Birr'),
    ('EUR', 2, 'Euro'),
    ('FJD', 2, 'Fijian Dollar'),
    ('FKP', 2, 'Falkland Islands Pound'),
    ('GBP', 2, 'Pound Sterling'),
    ('GEL', 2, 'Georgian Lari'),
    ('GIP', 2, 'Gibraltar Pound'),
    ('GMD', 2, 'Gambian Dalasi'),
    ('GTQ', 2, 'Guatemalan Quetzal'),
    ('GYD', 2, 'Guyanese Dollar'),
    ('HKD', 2, 'Hong Kong Dollar'),
    ('HNL', 2, 'Honduran Lempira'),
    ('HTG', 2, 'Haitian Gourde'),
    ('HUF', 2, 'Hungarian Forint'),
    ('IDR', 2, 'Indonesian Rupiah'),
    ('ILS', 2, 'Israeli New Shekel'),
    ('INR', 2, 'Indian Rupee'),
    ('JMD', 2, 'Jamaican Dollar'),
    ('KES', 2, 'Kenyan Shilling'),
    ('KGS', 2, 'Kyrgystani Som'),
    ('KHR', 2, 'Cambodian Riel'),
    ('KYD', 2, 'Cayman Islands Dollar'),
    ('KZT', 2, 'Kazakhstani Tenge'),
    ('LAK', 2, 'Laotian Kip'),
    ('LBP', 2, 'Lebanese Pound'),
    ('LKR', 2, 'Sri Lankan Rupee'),
    ('LRD', 2, 'Liberian Dollar'),
    ('LSL', 2, 'Lesotho Loti'),
    ('MAD', 2, 'Moroccan Dirham'),
    ('MDL', 2, 'Moldovan Leu'),
    ('MKD', 2, 'Macedonian Denar'),
    ('MMK', 2, 'Myanmar Kyat'),
    ('MNT', 2, 'Mongolian Tugrik'),
    ('MOP', 2, 'Macanese Pataca'),
    ('MUR', 2, 'Mauritian Rupee'),
    ('MVR', 2, 'Maldivian Rufiyaa'),
    ('MWK', 2, 'Malawian Kwacha'),
    ('MXN', 2, 'Mexican Peso'),
    ('MYR', 2, 'Malaysian Ringgit'),
    ('MZN', 2, 'Mozambican Metical'),
    ('NAD', 2, 'Namibian Dollar'),
    ('NGN', 2, 'Nigerian Naira'),
    ('NIO', 2, 'Nicaraguan Cordoba'),
    ('NOK', 2, 'Norwegian Krone'),
    ('NPR', 2, 'Nepalese Rupee'),
    ('NZD', 2, 'New Zealand Dollar'),
    ('PAB', 2, 'Panamanian Balboa'),
    ('PEN', 2, 'Peruvian Sol'),
    ('PGK', 2, 'Papua New Guinean Kina'),
    ('PHP', 2, 'Philippine Peso'),
    ('PKR', 2, 'Pakistani Rupee'),
    ('PLN', 2, 'Polish Zloty'),
    ('QAR', 2, 'Qatari Riyal'),
    ('RON', 2, 'Romanian Leu'),
    ('RSD', 2, 'Serbian Dinar'),
    ('RUB', 2, 'Russian Ruble'),
    ('SAR', 2, 'Saudi Riyal'),
    ('SBD', 2, 'Solomon Islands Dollar'),
    ('SCR', 2, 'Seychellois Rupee'),
    ('SEK', 2, 'Swedish Krona'),
    ('SGD', 2, 'Singapore Dollar'),
    ('SHP', 2, 'Saint Helena Pound'),
    ('SLE', 2, 'Sierra Leonean Leone'),
    ('SOS', 2, 'Somali Shilling'),
    ('SRD', 2, 'Surinamese Dollar'),
    ('STD', 2, 'Sao Tome and Principe Dobra'),
    ('SYP', 2, 'Syrian Pound'),
    ('SZL', 2, 'Swazi Lilangeni'),
    ('THB', 2, 'Thai Baht'),
    ('TJS', 2, 'Tajikistani Somoni'),
    ('TOP', 2, 'Tongan Paanga'),
    ('TRY', 2, 'Turkish Lira'),
    ('TTD', 2, 'Trinidad and Tobago Dollar'),
    ('TWD', 2, 'New Taiwan Dollar'),
    ('TZS', 2, 'Tanzanian Shilling'),
    ('UAH', 2, 'Ukrainian Hryvnia'),
    ('USD', 2, 'US Dollar'),
    ('UYU', 2, 'Uruguayan Peso'),
    ('UZS', 2, 'Uzbekistani Som'),
    ('WST', 2, 'Samoan Tala'),
    ('XCD', 2, 'East Caribbean Dollar'),
    ('XCG', 2, 'Caribbean Guilder'),
    ('YER', 2, 'Yemeni Rial'),
    ('ZAR', 2, 'South African Rand'),
    ('ZMW', 2, 'Zambian Kwacha')
ON CONFLICT ("Code") DO NOTHING;

CREATE OR REPLACE FUNCTION "Payments".guard_refund_transition() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Refunds cannot be deleted' USING ERRCODE = '55000'; END IF;
    IF (NEW."Id", NEW."PurchaseId", NEW."TenantId", NEW."ProviderAccountId", NEW."PaymentReviewCaseId", NEW."Source", NEW."RequestedByUserId", NEW."Reason", NEW."ReasonCode", NEW."RevokeAccess", NEW."Amount", NEW."Currency", NEW."CreatedAt") IS DISTINCT FROM
       (OLD."Id", OLD."PurchaseId", OLD."TenantId", OLD."ProviderAccountId", OLD."PaymentReviewCaseId", OLD."Source", OLD."RequestedByUserId", OLD."Reason", OLD."ReasonCode", OLD."RevokeAccess", OLD."Amount", OLD."Currency", OLD."CreatedAt") THEN
        RAISE EXCEPTION 'Refund intent is immutable' USING ERRCODE = '55000';
    END IF;
    IF OLD."Status" = 'Pending' AND NEW."Status" = 'Pending'
       AND OLD."ExternalRefundId" IS NULL AND NEW."ExternalRefundId" IS NOT NULL
       AND NEW."CompletedAt" IS NULL
       AND NEW."ProviderTransactionId" IS NOT DISTINCT FROM OLD."ProviderTransactionId"
       AND NEW."ProviderFeeRefunded" IS NOT DISTINCT FROM OLD."ProviderFeeRefunded" THEN
        RETURN NEW;
    END IF;
    IF OLD."Status" <> 'Pending' OR NEW."Status" NOT IN ('Succeeded', 'Failed') OR NEW."CompletedAt" IS NULL THEN
        RAISE EXCEPTION 'Invalid Refund transition' USING ERRCODE = '55000';
    END IF;
    IF OLD."ProviderTransactionId" IS NOT NULL AND NEW."ProviderTransactionId" IS DISTINCT FROM OLD."ProviderTransactionId" THEN RAISE EXCEPTION 'Refund movement identity is immutable' USING ERRCODE = '55000'; END IF;
    IF OLD."ExternalRefundId" IS NOT NULL AND NEW."ExternalRefundId" IS DISTINCT FROM OLD."ExternalRefundId" THEN RAISE EXCEPTION 'External refund ID is immutable once set' USING ERRCODE = '55000'; END IF;
    IF OLD."ProviderFeeRefunded" <> 0 AND NEW."ProviderFeeRefunded" IS DISTINCT FROM OLD."ProviderFeeRefunded" THEN RAISE EXCEPTION 'Refund fee is immutable once reported' USING ERRCODE = '55000'; END IF;
    IF NEW."Status" = 'Succeeded' AND (NEW."ProviderTransactionId" IS NULL OR (NEW."ExternalRefundId" IS NULL AND NOT (NEW."Source" = 'ProviderSupport' AND NEW."PaymentReviewCaseId" IS NOT NULL))) THEN
        RAISE EXCEPTION 'Succeeded refund requires provider movement evidence' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE FUNCTION "Payments".guard_dispute_transition() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, "Payments" AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Disputes cannot be deleted' USING ERRCODE = '55000'; END IF;
    IF (NEW."Id", NEW."PurchaseId", NEW."TenantId", NEW."ProviderAccountId", NEW."ExternalDisputeId", NEW."Reason", NEW."Amount", NEW."Currency", NEW."OpenedAt") IS DISTINCT FROM
       (OLD."Id", OLD."PurchaseId", OLD."TenantId", OLD."ProviderAccountId", OLD."ExternalDisputeId", OLD."Reason", OLD."Amount", OLD."Currency", OLD."OpenedAt") THEN
        RAISE EXCEPTION 'Invalid Dispute transition' USING ERRCODE = '55000';
    END IF;
    IF NOT "Payments".enforce_minor_units(NEW."ProviderDisputeFee", NEW."Currency") THEN
        RAISE EXCEPTION 'Dispute money facts exceed currency minor-unit precision' USING ERRCODE = '23514';
    END IF;
    IF OLD."ProviderDisputeFee" <> 0 AND NEW."ProviderDisputeFee" IS DISTINCT FROM OLD."ProviderDisputeFee" THEN
        RAISE EXCEPTION 'Dispute fee is set once' USING ERRCODE = '55000';
    END IF;
    IF OLD."Status" = 'Open' AND NEW."Status" = 'Open'
       AND OLD."ProviderDisputeFee" = 0 AND NEW."ProviderDisputeFee" >= 0
       AND NEW."ResolvedAt" IS NULL
       AND NEW."ResolvedByUserId" IS NOT DISTINCT FROM OLD."ResolvedByUserId"
       AND NEW."OutcomeNotes" IS NOT DISTINCT FROM OLD."OutcomeNotes" THEN
        RETURN NEW;
    END IF;
    IF OLD."Status" = 'Lost' AND NEW."Status" = 'Lost'
       AND OLD."ProviderDisputeFee" = 0 AND NEW."ProviderDisputeFee" >= 0
       AND NEW."ResolvedAt" IS NOT DISTINCT FROM OLD."ResolvedAt"
       AND NEW."ResolvedByUserId" IS NOT DISTINCT FROM OLD."ResolvedByUserId"
       AND NEW."OutcomeNotes" IS NOT DISTINCT FROM OLD."OutcomeNotes" THEN
        RETURN NEW;
    END IF;
    IF OLD."Status" <> 'Open' OR NEW."Status" NOT IN ('Won', 'Lost') OR NEW."ResolvedAt" IS NULL THEN
        RAISE EXCEPTION 'Invalid Dispute transition' USING ERRCODE = '55000';
    END IF;
    RETURN NEW;
END;
$$;

INSERT INTO "Payments"."__PaymentsMigrationHistory" ("MigrationId", "ProductVersion")
VALUES ('20261218000000_Slice4StripeRefinements', 'PostgreSQL-SQL-4')
ON CONFLICT ("MigrationId") DO NOTHING;
