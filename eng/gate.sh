#!/usr/bin/env bash
# The same sequence as .github/workflows/ci.yml; change both together.
# Usage: eng/gate.sh [extra dotnet test arguments]
set -euo pipefail

cd "$(dirname "$0")/.."
configuration="${CONFIGURATION:-Release}"
packages="$PWD/artifacts/gate-packages"

rm -rf "$packages"

echo "== NFR-44 restore with NuGet audit"
dotnet restore Bellhop.slnx

echo "== TECH-1 TECH-3 build"
dotnet build Bellhop.slnx --no-restore -c "$configuration"

echo "== TECH-1 pack"
dotnet pack Bellhop.slnx --no-build -c "$configuration" -o "$packages"

echo "== test"
BELLHOP_PACKAGES_DIR="$packages" dotnet test --solution Bellhop.slnx --no-build -c "$configuration" "$@"

echo "== gate passed"
