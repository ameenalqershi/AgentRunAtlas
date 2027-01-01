#!/usr/bin/env bash
# Checks an unpacked release on the platform it was built for: first start, page, project, stop and
# a second start with the same state.   eng/smoke.sh PATH_TO_ATLAS
set -euo pipefail
atlas=${1:?Name the agentrunatlas program}
work=$(mktemp -d)
export ATLAS_HOME="$work/state" CLAUDE_CONFIG_DIR="$work/claude" CODEX_HOME="$work/codex"
trap '"$atlas" stop >/dev/null 2>&1 || true; sleep 1; rm -rf "$work" || true' EXIT
mkdir -p "$work/project/src"
echo 'class Smoke { }' > "$work/project/src/Smoke.cs"

"$atlas" --version
"$atlas" projects add "$work/project" --logs none
for round in first second; do
  "$atlas" up --detach
  address=$("$atlas" status --json | grep -o 'http://127.0.0.1:[0-9]*' | head -1)
  page=$(curl --noproxy '*' -fsS "$address/")
  grep -q '<div id="root">' <<<"$page"
  script=$(grep -o 'assets/[^"]*\.js' <<<"$page" | head -1)
  curl --noproxy '*' -fsS "$address/$script" -o /dev/null
  [[ $(curl --noproxy '*' -s -o /dev/null -w '%{http_code}' "${address}/api/v1/status") == 401 ]]
  "$atlas" status | grep -q project
  "$atlas" stop
  echo "The $round start passed."
done
[[ ! -e "$work/project/PLAN.md" ]]
