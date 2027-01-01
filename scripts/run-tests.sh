#!/usr/bin/env bash
set -uo pipefail

# Runs module, integration, and architecture tests sequentially with compact output.
# Usage: scripts/run-tests.sh [--build] [--restore] [--unit | --integration] [--module Name]

build_flag="--no-build"
restore_flag="--no-restore"
mode="all"
module_filter=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --build) build_flag="" ;;
    --restore) restore_flag="" ;;
    --unit) mode="unit" ;;
    --integration) mode="integration" ;;
    --module)
      module_filter="${2:-}"
      shift
      ;;
    -h|--help)
      echo "Usage: $0 [--build] [--restore] [--unit | --integration] [--module Name]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 2
      ;;
  esac
  shift
done

mapfile -t projects < <(find tests/Modules tests/integration tests/ArchitectureTests -name '*.csproj' 2>/dev/null | sort)

selected=()
for proj in "${projects[@]}"; do
  name="$(basename "$proj" .csproj)"
  if [[ -n "$module_filter" && "${name,,}" != *"${module_filter,,}"* ]]; then
    continue
  fi
  if [[ "$mode" == "unit" && "$name" == *".Tests.Integration" ]]; then
    continue
  fi
  if [[ "$mode" == "integration" && "$name" != *".Tests.Integration" ]]; then
    continue
  fi
  selected+=("$proj")
done

if [[ ${#selected[@]} -eq 0 ]]; then
  echo "No matching test projects found." >&2
  exit 1
fi

tmp="$(mktemp)"
trap 'rm -f "$tmp"' EXIT

printf '| Project | Passed | Failed | Skipped | Status |\n'
printf '|---|---:|---:|---:|---|\n'

total_passed=0
total_failed=0
total_skipped=0
any_failed=0
failures=()

for proj in "${selected[@]}"; do
  name="$(basename "$proj" .csproj)"
  # Redirect to a file so credential-provider grandchild processes cannot hold stdout pipes open.
  cmd=(dotnet test "$proj")
  [[ -n "$build_flag" ]] && cmd+=("$build_flag")
  [[ -n "$restore_flag" ]] && cmd+=("$restore_flag")
  cmd+=(-v q --nologo)

  "${cmd[@]}" >"$tmp" 2>&1
  rc=$?

  summary="$(grep -E '^(Passed!|Failed!)' "$tmp" | tail -n 1 || true)"
  if [[ -n "$summary" ]]; then
    passed="$(sed -n 's/.*Passed:[[:space:]]*\([0-9]\+\).*/\1/p' <<< "$summary")"
    failed="$(sed -n 's/.*Failed:[[:space:]]*\([0-9]\+\).*/\1/p' <<< "$summary")"
    skipped="$(sed -n 's/.*Skipped:[[:space:]]*\([0-9]\+\).*/\1/p' <<< "$summary")"
    passed="${passed:-0}"
    failed="${failed:-0}"
    skipped="${skipped:-0}"
    status="OK"
    if [[ "$failed" -gt 0 || $rc -ne 0 ]]; then
      status="FAIL"
      any_failed=1
      while IFS= read -r line; do
        failures+=("- $name: $line")
      done < <(grep -E '^[[:space:]]*Failed |\[FAIL\]' "$tmp" | head -n 10)
    fi
    total_passed=$((total_passed + passed))
    total_failed=$((total_failed + failed))
    total_skipped=$((total_skipped + skipped))
    printf '| %s | %d | %d | %d | %s |\n' "$name" "$passed" "$failed" "$skipped" "$status"
  else
    any_failed=1
    reason="$(grep -m 1 -E 'error |NOT_BUILT|does not exist' "$tmp" || tail -n 1 "$tmp" || echo "exit $rc")"
    failures+=("- $name: $reason")
    printf '| %s | - | - | - | ERROR |\n' "$name"
  fi
done

printf '\n**Total:** %d passed, %d failed, %d skipped (%d projects)\n' "$total_passed" "$total_failed" "$total_skipped" "${#selected[@]}"

if [[ ${#failures[@]} -gt 0 ]]; then
  printf '\nFailures:\n'
  printf '%s\n' "${failures[@]}"
fi

exit "$any_failed"
