#!/usr/bin/env bash
# Reports non-test C# line counts against the size budgets from the design's decisions:
# about 8,000 lines for the bridge and about 6,000 for everything else. Physical lines,
# blank lines included. Reports only; it never fails the build.
set -euo pipefail
cd "$(dirname "$0")/.."

count() {
  # $@: directories under src/
  local total=0 n
  for d in "$@"; do
    [ -d "src/$d" ] || continue
    n=$(find "src/$d" -name '*.cs' -not -path '*/bin/*' -not -path '*/obj/*' -exec cat {} + 2>/dev/null | wc -l)
    total=$((total + n))
  done
  echo "$total"
}

bridge_dirs=()
other_dirs=()
if [ -d src ]; then
  for d in src/*/; do
    name=$(basename "$d")
    case "$name" in
      *Bridge*) bridge_dirs+=("$name") ;;
      *) other_dirs+=("$name") ;;
    esac
  done
fi

bridge=$(count "${bridge_dirs[@]+"${bridge_dirs[@]}"}")
other=$(count "${other_dirs[@]+"${other_dirs[@]}"}")

servers=$(find servers -name '*.cs' -not -path '*/bin/*' -not -path '*/obj/*' -exec cat {} + 2>/dev/null | wc -l)
ui=$(find ui \( -name '*.cs' -o -name '*.razor' \) -not -path '*/bin/*' -not -path '*/obj/*' -exec cat {} + 2>/dev/null | wc -l)

printf 'Bridge:          %6d of ~8000 lines\n' "$bridge"
printf 'Everything else: %6d of ~6000 lines\n' "$other"
printf 'MCP servers:     %6d lines (servers/, outside the budget)\n' "$servers"
printf 'Web UI:          %6d lines (ui/, outside the budget)\n' "$ui"
[ "$bridge" -le 8000 ] || echo "::warning::Bridge is over its ~8000-line budget"
[ "$other" -le 6000 ] || echo "::warning::Kernel and the rest are over their ~6000-line budget"
