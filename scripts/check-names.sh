#!/usr/bin/env bash
# Checks that the name of the product the gateway came from appears nowhere: in the repository's files, or with
# --packages <dir>, in the packages' files and their assemblies' strings. AbpAi is its own product; the guide for that
# product's move (docs/moving-onto-abp-ai.md) and the history may name it. Pack as CI does (ContinuousIntegrationBuild),
# or the checkout's own path is in the assemblies. Exits 1 with each place found.
set -euo pipefail
cd "$(dirname "$0")/.."

pattern='[Tt][Oo][Dd][Aa](?![Yy])|تودا'
# Files that name the old product on purpose: the history, the guide for the product moving over, and this check.
allowed=(CHANGELOG.md docs/moving-onto-abp-ai.md scripts/check-names.sh)

found=0
report() { # where, line
  echo "$1: $2" >&2
  found=1
}

if [[ "${1:-}" == "--packages" ]]; then
  dir="${2:?give the folder the packages were packed to}"
  work=$(mktemp -d)
  trap 'rm -rf "$work"' EXIT
  for package in "$dir"/*.nupkg "$dir"/*.snupkg; do
    [[ -e "$package" ]] || continue
    mkdir -p "$work/$(basename "$package")"
    unzip -q -o "$package" -d "$work/$(basename "$package")"
  done
  while IFS= read -r file; do
    while IFS= read -r line; do report "${file#"$work"/}" "$line"; done < <(grep -aoP "[^\x00-\x1f\"<>]{0,40}($pattern)[^\x00-\x1f\"<>]{0,40}" "$file" | sort -u)
  done < <(grep -rlaP "$pattern" "$work" || true)
else
  # git grep finds nothing outside a checkout (a git archive copy), which would pass in silence.
  git rev-parse --git-dir >/dev/null 2>&1 || { echo "Not a git checkout: run this in the repository, or with --packages." >&2; exit 2; }
  exclude=()
  for path in "${allowed[@]}"; do exclude+=(":!$path"); done
  while IFS= read -r hit; do
    report "${hit%%:*}" "${hit#*:}"
  done < <(git grep -nP "$pattern" -- . "${exclude[@]}" || true)
  # File and folder names too.
  while IFS= read -r path; do report "$path" "(its name)"; done < <(git ls-files | grep -P "$pattern" | grep -vxF -f <(printf '%s\n' "${allowed[@]}") || true)
fi

if [[ $found == 1 ]]; then
  echo "The old product's name is above: AbpAi names no product but its own." >&2
  exit 1
fi
echo "No old product name${1:+ in the packages}."
