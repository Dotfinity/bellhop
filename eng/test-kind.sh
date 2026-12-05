#!/usr/bin/env bash
# Runs one kind of tests: every test project in tests/<kind>/ (unit, integration or e2e), or all of Bellhop.slnx.
# Usage: eng/test-kind.sh unit|integration|e2e|all [extra dotnet test arguments]
set -euo pipefail

cd "$(dirname "$0")/.."
kind="${1:-}"
case "$kind" in
  unit | integration | e2e | all) shift ;;
  *) echo "usage: eng/test-kind.sh unit|integration|e2e|all [dotnet test arguments]" >&2; exit 2 ;;
esac

# CI runs the kinds in separate jobs, so a test project outside the kind folders would run in none of them.
stray=$(find tests -name '*.Tests.csproj' \
  -not -path 'tests/unit/*' -not -path 'tests/integration/*' -not -path 'tests/e2e/*')
if [ -n "$stray" ]; then
  echo "Test projects outside tests/unit, tests/integration and tests/e2e;" >&2
  echo "move each to the folder of its kind:" >&2
  echo "$stray" >&2
  exit 1
fi

if [ "$kind" = all ]; then
  exec dotnet test --solution Bellhop.slnx "$@"
fi

# A solution filter of the kind's projects, made from the folder so a new project cannot be left out of it. The
# acceptance tests' apps are deeper than one folder down, so they are not test projects of the kind. The samples' tests
# show how an application lays out its own, so they stay with the samples and run with the integration tests.
projects=(tests/"$kind"/*/*.Tests.csproj)
if [ "$kind" = integration ]; then
  projects+=(samples/*/*.Tests.csproj)
fi

mkdir -p artifacts
filter="artifacts/tests-$kind.slnf"
{
  echo '{ "solution": { "path": "../Bellhop.slnx", "projects": ['
  first=1
  for project in "${projects[@]}"; do
    [ "$first" = 1 ] || echo ','
    printf '  "%s"' "$project"
    first=0
  done
  echo ''
  echo '] } }'
} > "$filter"

dotnet test --solution "$filter" "$@"
