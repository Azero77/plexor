#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
PORT="${AWS_EMULATOR_PORT:-9297}"

"$SCRIPT_DIR/bootstrap.sh"

(
  # shellcheck disable=SC1090
  . "$HOME/.aws/emulator/${PORT}.env"
  export AWS__UseEmulator=true
  exec dotnet run --project "$REPO_ROOT/src/alphazero-api/aspire/AlphaZero.AppHost/AlphaZero.AppHost.csproj" "$@"
)
