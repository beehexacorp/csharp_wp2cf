#!/usr/bin/env bash
# Compare both sample pipelines against the same local, deterministic site; never deploy.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
php_repo=${PHP_WP2CF_REPO:-"$root/../php_wp2cf"}
work=$(mktemp -d "${TMPDIR:-/tmp}/wp2cf-sample-parity.XXXXXXXX")
port=${WP2CF_FIXTURE_PORT:-8917}
python3 "$root/tests/fixture.py" "$port" > "$work/origin.log" 2>&1 &
server=$!
trap 'kill "$server" 2>/dev/null || true' EXIT
origin="http://127.0.0.1:$port"
for _ in {1..50}; do curl -fsS "$origin/wp-json/" > /dev/null 2>&1 && break; sleep .1; done
kill -0 "$server"
export WP2CF_CONFIG=/dev/null WP2CF_NO_DEPLOY=1 WP2CF_NO_COMPARE=0 PUBLIC_PREVIEW=0
printf 'Sample reports in %s\n' "$work"
"$root/bin/wp2cf" migrate "$origin" "$work/cs" --concurrency 2 > "$work/cs.log" &
cs=$!
"$php_repo/bin/wp2cf" migrate "$origin" "$work/php" --concurrency 2 > "$work/php.log" &
php=$!
rc=0
wait "$cs" || rc=1
wait "$php" || rc=1
if ((rc)); then tail -40 "$work/"{cs,php}.log; exit "$rc"; fi
python3 - "$work" <<'PY'
import json
from pathlib import Path
import sys
root = Path(sys.argv[1])
print("Edition | URL coverage | Average visual diff | Successful comparisons")
for edition in ("cs", "php"):
    verify = json.loads((root / edition / "migration/verify.json").read_text())
    rows = json.loads((root / edition / "migration/compare/report.json").read_text())
    diff = [r["diffPct"] for r in rows if "diffPct" in r]
    assert verify["oldUrls"] == verify["oldUrlsServed"] == 3, verify
    assert len(diff) == 6, rows
    print(f"{edition} | {verify['coverage']}% (3/3) | {sum(diff)/len(diff):.2f}% | {len(diff)}/6")
PY
"$root/tests/build-parity.sh" "$work/php"
