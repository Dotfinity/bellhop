#!/usr/bin/env bash
# Runs the benchmark harness (tests/e2e/Bellhop.Benchmarks.E2E.Tests) the same way on a developer machine and on a GitHub runner:
# PostgreSQL, Redis and the harness each in a Docker container on a network of their own, all three confined to the
# same CPUs (two by default) and the harness to 8 GB, the size of the owner's reference machine. Nothing is
# published to the host, and every container is removed on exit.
#
# Usage: eng/benchmark.sh [short|full] [NFR-5 NFR-6 ...]   (default: full, every measure, one at a time)
#
# short runs each measure for a few seconds with a handful of samples, to check the harness; only full measures.
# Results land in artifacts/benchmarks/<UTC time>/: a JSON file and a Markdown fragment per measure, and summary.md.
# Each records the machine it ran on; a result counts as reference only from a GitHub-hosted runner (see the harness's
# MachineInfo), anything else is indicative. The exit code is the harness's: non-zero when a measure failed or was
# incomplete.
#
# Optional environment:
#   BELLHOP_BENCH_CPUS            cpuset shared by the three containers (default 0,1)
#   BELLHOP_BENCH_MEMORY          the harness container's memory limit (default 8g)
#   BELLHOP_BENCH_POSTGRES_IMAGE  default postgres:18-alpine
#   BELLHOP_BENCH_REDIS_IMAGE     default redis:7.2.17-alpine
#   BELLHOP_BENCH_RUNTIME_IMAGE   default mcr.microsoft.com/dotnet/runtime:10.0
set -euo pipefail

cd "$(dirname "$0")/.."

mode="${1:-full}"
if [[ $# -gt 0 ]]; then
  shift
fi

if [[ "$mode" != "short" && "$mode" != "full" ]]; then
  echo "The mode is short or full, not \"$mode\". Usage: eng/benchmark.sh [short|full] [NFR-5 NFR-6 ...]" >&2
  exit 2
fi

# xunit's own options: the harness runs as a plain executable here. Filters of different kinds must all match, so the
# harness's unit tests, which carry the same NFR traits, stay out.
filters=(-namespace "Bellhop.Benchmarks.Tests.Measures")
for measure in "$@"; do
  if [[ ! "$measure" =~ ^NFR-[5-9]$ ]]; then
    echo "\"$measure\" is not a measure; the measures are NFR-5 to NFR-9." >&2
    exit 2
  fi
  filters+=(-trait "Req=$measure")
done

cpus="${BELLHOP_BENCH_CPUS:-0,1}"
memory="${BELLHOP_BENCH_MEMORY:-8g}"
postgres_image="${BELLHOP_BENCH_POSTGRES_IMAGE:-postgres:18-alpine}"
redis_image="${BELLHOP_BENCH_REDIS_IMAGE:-redis:7.2.17-alpine}"
runtime_image="${BELLHOP_BENCH_RUNTIME_IMAGE:-mcr.microsoft.com/dotnet/runtime:10.0}"

stamp="$(date -u +%Y%m%dT%H%M%SZ)"
app="$PWD/artifacts/benchmarks/app"
results="$PWD/artifacts/benchmarks/$stamp"
mkdir -p "$results"

# Git Bash on Windows rewrites arguments that look like paths and hands Docker its own path form; Docker needs neither.
export MSYS_NO_PATHCONV=1
host_path() {
  if command -v cygpath > /dev/null; then cygpath -w "$1"; else echo "$1"; fi
}

run_id="bellhop-bench-$stamp-$$"
network="$run_id"
postgres="$run_id-postgres"
redis="$run_id-redis"
harness="$run_id-harness"

cleanup() {
  docker rm --force --volumes "$harness" "$postgres" "$redis" > /dev/null 2>&1 || true
  docker network rm "$network" > /dev/null 2>&1 || true
}
trap cleanup EXIT

echo "== publish the harness"
# A test project is not publishable by default; published, it runs where only the runtime is installed.
rm -rf "$app"
dotnet publish tests/e2e/Bellhop.Benchmarks.E2E.Tests -c Release -f net10.0 -p:IsPublishable=true -o "$(host_path "$app")" --nologo -v quiet

echo "== start $postgres_image and $redis_image on cpuset $cpus"
# A throwaway password: the server is reachable only from the run's own network.
password="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
docker network create "$network" > /dev/null
# Servers as production runs them: PostgreSQL's defaults, fsync on; Redis with the append-only file the Redis store
# warns about when it is off (event 4308), at its default fsync of once a second.
docker run --detach --name "$postgres" --network "$network" --cpuset-cpus "$cpus" \
  --label bellhop-benchmarks=1 --env POSTGRES_PASSWORD="$password" "$postgres_image" > /dev/null
docker run --detach --name "$redis" --network "$network" --cpuset-cpus "$cpus" \
  --label bellhop-benchmarks=1 "$redis_image" --appendonly yes > /dev/null

host="$(uname -srm), $(getconf _NPROCESSORS_ONLN 2> /dev/null || echo '?') CPUs"
docker_host="$(docker info --format '{{.OperatingSystem}}, {{.NCPU}} CPUs, {{.MemTotal}} bytes' 2> /dev/null || echo unknown)"
description="host: $host; Docker: $docker_host; harness and servers share cpuset $cpus; harness memory limit $memory, servers unlimited"

user_args=()
if [[ "$(uname -s)" == Linux ]]; then
  # Results written as the caller, so they can be removed and uploaded without root.
  user_args=(--user "$(id -u):$(id -g)")
fi

echo "== run the $mode measures"
status=0
# Expanded this way because bash before 4.4 treats an empty array as unset under set -u.
docker run --rm --name "$harness" --network "$network" --cpuset-cpus "$cpus" --memory "$memory" \
  ${user_args[@]+"${user_args[@]}"} \
  --volume "$(host_path "$app"):/app:ro" \
  --volume "$(host_path "$results"):/results" \
  --env HOME=/tmp \
  --env BELLHOP_BENCHMARK="$mode" \
  --env BELLHOP_BENCH_POSTGRES="Host=$postgres;Username=postgres;Password=$password;Database=postgres" \
  --env BELLHOP_BENCH_REDIS="$redis:6379" \
  --env BELLHOP_BENCH_RESULTS=/results \
  --env BELLHOP_BENCH_HOST="$description" \
  --env BELLHOP_BENCH_POSTGRES_IMAGE="$postgres_image" \
  --env BELLHOP_BENCH_REDIS_IMAGE="$redis_image" \
  --env BELLHOP_BENCH_SERVER_LOCATION="Docker container on the same machine and network as the harness, cpuset $cpus" \
  --env BELLHOP_BENCH_COMMIT="$(git rev-parse HEAD 2> /dev/null || echo unknown)" \
  --env GITHUB_ACTIONS --env RUNNER_ENVIRONMENT --env RUNNER_OS --env ImageOS --env ImageVersion \
  --env GITHUB_SHA --env GITHUB_RUN_ID \
  "$runtime_image" dotnet /app/Bellhop.Benchmarks.E2E.Tests.dll -showLiveOutput "${filters[@]}" || status=$?

# A measure that left no record must still show in the summary, so a missing one cannot pass for a result.
selected=("$@")
if [[ ${#selected[@]} -eq 0 ]]; then
  selected=(NFR-5 NFR-6 NFR-7 NFR-8 NFR-9)
fi
{
  if compgen -G "$results/NFR-*.md" > /dev/null; then
    cat "$results"/NFR-*.md
  fi
  for measure in "${selected[@]}"; do
    if ! compgen -G "$results/$measure-*.md" > /dev/null; then
      printf '### %s\n\n**No result**: the run ended before this measure wrote one.\n\n' "$measure"
    fi
  done
  printf 'Harness exit code: %s (%s mode).\n' "$status" "$mode"
} > "$results/summary.md"
echo "== results in artifacts/benchmarks/$stamp"

exit "$status"
