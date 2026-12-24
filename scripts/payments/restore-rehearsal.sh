#!/usr/bin/env bash
set -euo pipefail

# AlphaZero Payments PITR / Backup Restore Rehearsal Script
# Usage:
#   ./scripts/payments/restore-rehearsal.sh <SOURCE_DB_URL> <TARGET_DB_URL>
#
# Performs:
#   1. pg_dump of the source database (custom format, schema + data)
#   2. pg_restore into a clean target database
#   3. LedgerInternal double-entry balance check (must have 0 unbalanced entries)
#   4. WebhookEventPayloads manifest verification (Archived rows must retain ArchiveObjectKey, ContentHash, ArchivedAt)

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 <SOURCE_DB_URL> <TARGET_DB_URL>" >&2
  exit 2
fi

SOURCE_DB_URL="$1"
TARGET_DB_URL="$2"
DUMP_FILE="$(mktemp /tmp/payments-restore-rehearsal-XXXXXX.dump)"
trap 'rm -f "$DUMP_FILE"' EXIT

for bin in pg_dump pg_restore psql; do
  if ! command -v "$bin" >/dev/null 2>&1; then
    echo "ERROR: Required tool '$bin' is not installed on PATH." >&2
    exit 1
  fi
done

echo "[1/4] Dumping source database..."
pg_dump --format=custom --no-owner --no-privileges --file="$DUMP_FILE" "$SOURCE_DB_URL"

echo "[2/4] Restoring dump into target database..."
pg_restore --no-owner --no-privileges --clean --if-exists --dbname="$TARGET_DB_URL" "$DUMP_FILE"

echo "[3/4] Running LedgerInternal double-entry balance check on restored DB..."
UNBALANCED_COUNT="$(psql "$TARGET_DB_URL" -v ON_ERROR_STOP=1 -tAc '
  SELECT COUNT(*) FROM (
    SELECT e."Id"
    FROM "Payments"."LedgerEntries" e
    LEFT JOIN "Payments"."LedgerLines" l ON l."EntryId" = e."Id"
    GROUP BY e."Id"
    HAVING COUNT(l."Id") < 2
       OR COALESCE(SUM(CASE WHEN l."Direction" = '\''Debit'\'' THEN l."Amount" ELSE 0 END), 0)
       <> COALESCE(SUM(CASE WHEN l."Direction" = '\''Credit'\'' THEN l."Amount" ELSE 0 END), 0)
  ) bad;
')"

if [[ "${UNBALANCED_COUNT:-1}" != "0" ]]; then
  echo "FAIL: Restored database has ${UNBALANCED_COUNT} unbalanced or incomplete LedgerEntries." >&2
  exit 1
fi
echo "PASS: LedgerInternal double-entry check found 0 unbalanced entries."

echo "[4/4] Verifying WebhookEventPayloads archive manifest integrity on restored DB..."
BROKEN_MANIFESTS="$(psql "$TARGET_DB_URL" -v ON_ERROR_STOP=1 -tAc '
  SELECT COUNT(*)
  FROM "Payments"."WebhookEventPayloads"
  WHERE "ArchiveState" = '\''Archived'\''
    AND (
      "Payload" IS NOT NULL
      OR "ArchiveObjectKey" IS NULL
      OR "ContentHash" IS NULL
      OR "ArchivedAt" IS NULL
    );
')"

if [[ "${BROKEN_MANIFESTS:-1}" != "0" ]]; then
  echo "FAIL: Restored database has ${BROKEN_MANIFESTS} broken Archived WebhookEventPayloads manifests." >&2
  exit 1
fi
echo "PASS: WebhookEventPayloads manifest verification found 0 broken manifests."

echo "Restore rehearsal SUCCEEDED."
