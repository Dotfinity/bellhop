#!/usr/bin/env bash
# The same sequence as .github/workflows/ci.yml; change both together. CI runs only the unit tests on a push or pull
# request, and the integration and e2e tests on a manual run that picks them; the gate runs all of them unless --kind
# picks one.
# Usage: eng/gate.sh [--kind unit|integration|e2e|all] [extra dotnet test arguments]
set -euo pipefail

cd "$(dirname "$0")/.."
configuration="${CONFIGURATION:-Release}"
packages="$PWD/artifacts/gate-packages"

kind=all
if [ "${1:-}" = --kind ]; then
  kind="${2:?usage: eng/gate.sh [--kind unit|integration|e2e|all] [dotnet test arguments]}"
  shift 2
fi

rm -rf "$packages"

echo "== NFR-44 restore with NuGet audit"
dotnet restore Bellhop.slnx

echo "== TECH-1 TECH-3 build"
dotnet build Bellhop.slnx --no-restore -c "$configuration"

echo "== TECH-1 pack"
dotnet pack Bellhop.slnx --no-build -c "$configuration" -o "$packages"

echo "== test ($kind)"
BELLHOP_PACKAGES_DIR="$packages" bash eng/test-kind.sh "$kind" --no-build -c "$configuration" "$@"

echo "== gate passed"
