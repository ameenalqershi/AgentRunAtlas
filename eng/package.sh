#!/usr/bin/env bash
# Builds the release archives for one platform. Nothing is published.
#   eng/package.sh RID OUTPUT_DIRECTORY
# The web application must be built first: (cd apps/web && npm ci && npm run build)
set -euo pipefail
cd "$(dirname "$0")/.."
rid=${1:?Name a runtime identifier, such as linux-x64}
mkdir -p "${2:?Name an output directory}"
out=$(cd "$2" && pwd)
[[ -f apps/web/dist/index.html ]] || { echo "Build apps/web first." >&2; exit 1; }
version=$(dotnet msbuild src/AgentRunAtlas.Cli -getProperty:Version | tr -d '\r')
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
locks="$work/locks"
mkdir "$locks"
command -v cygpath >/dev/null && locks=$(cygpath -m "$locks")

# Resolves every package from the reviewed lock files first. The platform adds its own runtime pack, which
# the lock files do not list, so the second restore keeps its lock data apart.
dotnet restore AgentRunAtlas.slnx --locked-mode
pack() { # project, archive name
  local folder="$2-$version-$rid"
  dotnet publish "$1" -c Release -r "$rid" --self-contained -p:PublishSingleFile=true -p:DebugType=none -p:PackageLockDirectory="$locks" -o "$work/$folder"
  chmod -R a+rX "$work/$folder"
  cp LICENSE THIRD_PARTY_NOTICES.md "$work/$folder/"
  node eng/licenses.mjs "$1" > "$work/$folder/THIRD_PARTY_LICENSES.txt"
  if [[ $rid == win-* ]]; then
    (cd "$work" && 7z a -bso0 -tzip "$out/$folder.zip" "$folder")
  else
    tar -C "$work" -czf "$out/$folder.tar.gz" "$folder"
  fi
  echo "$folder"
}
pack src/AgentRunAtlas.Cli agentrunatlas
pack apps/desktop agentrunatlas-desktop
