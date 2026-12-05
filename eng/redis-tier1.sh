#!/usr/bin/env bash
# Runs Bellhop.Redis.Tests once per Tier 1 target, one target at a time, each with a log of its own under
# artifacts/redis-tier1/. A topology target starts several server processes, so targets never run side by side.
#
# Usage: eng/redis-tier1.sh [target ...]        (no target: every self-hosted one, in the order below)
#        eng/redis-tier1.sh --list
#
# The hosted targets run only when their connection string is set, and only the conformance suites (Req=TECH-105):
# hosted services refuse MONITOR and CONFIG, which the rest of the suite uses. Each connection string names the
# service's TLS endpoint, its ACL user and password, e.g. "my-cache.xxxxxx.cache.amazonaws.com:6379,ssl=true,user=bellhop,password=...".
#   BELLHOP_REDIS_ELASTICACHE             an ElastiCache for Valkey node-based cluster (cluster mode on)
#   BELLHOP_REDIS_ELASTICACHE_SERVERLESS  an ElastiCache Serverless cache for Valkey
#   BELLHOP_REDIS_MEMORYDB                an AWS MemoryDB cluster
#   BELLHOP_REDIS_MEMORYSTORE             a GCP Memorystore for Valkey instance (cluster mode on)
set -uo pipefail

cd "$(dirname "$0")/.."
configuration="${CONFIGURATION:-Release}"
logs="$PWD/artifacts/redis-tier1"

# name|image|topology|tls|acl
self_hosted=(
  "redis-7.2|redis:7.2.17-alpine|standalone||"
  "redis-8.12|redis:8.12.0-alpine|standalone||"
  "valkey-8.1|valkey/valkey:8.1.4-alpine|standalone||"
  "valkey-9.0|valkey/valkey:9.0.0-alpine|standalone||"
  "valkey-9.1|valkey/valkey:9.1.0-alpine|standalone||"
  "redis-7.2-tls-acl|redis:7.2.17-alpine|standalone|1|1"
  "valkey-9.1-sentinel-tls-acl|valkey/valkey:9.1.0-alpine|sentinel|1|1"
  "valkey-9.1-cluster-tls-acl|valkey/valkey:9.1.0-alpine|cluster|1|1"
)

# name|variable holding the connection string|topology
hosted=(
  "elasticache|BELLHOP_REDIS_ELASTICACHE|cluster"
  "elasticache-serverless|BELLHOP_REDIS_ELASTICACHE_SERVERLESS|cluster"
  "memorydb|BELLHOP_REDIS_MEMORYDB|cluster"
  "memorystore|BELLHOP_REDIS_MEMORYSTORE|cluster"
)

if [[ "${1:-}" == "--list" ]]; then
  for target in "${self_hosted[@]}" "${hosted[@]}"; do echo "${target%%|*}"; done
  exit 0
fi

wanted=("$@")
for name in "${wanted[@]}"; do
  known=false
  for target in "${self_hosted[@]}" "${hosted[@]}"; do [[ "${target%%|*}" == "$name" ]] && known=true; done
  $known || { echo "unknown target: $name (see --list)"; exit 2; }
done

# A run that was killed leaves its containers; they would hold ports and memory through the next one.
leftovers="$(docker ps -q --filter label=bellhop-tests=redis 2>/dev/null)"
if [[ -n "$leftovers" ]]; then
  echo "== containers of an earlier Redis test run are still running; remove them first: docker rm -f $(echo $leftovers)"
  exit 2
fi

ran=0
selected() {
  [[ ${#wanted[@]} -eq 0 ]] && return 0
  local name
  for name in "${wanted[@]}"; do [[ "$name" == "$1" ]] && return 0; done
  return 1
}

mkdir -p "$logs"
dotnet build tests/integration/Bellhop.Redis.Integration.Tests -c "$configuration" > "$logs/build.log" 2>&1 || { tail -40 "$logs/build.log"; exit 1; }

failed=()
for target in "${self_hosted[@]}"; do
  IFS='|' read -r name image topology tls acl <<< "$target"
  selected "$name" || continue
  echo "== $name: $image, $topology, TLS ${tls:-off}, ACL user ${acl:-off}"
  ran=$((ran + 1))
  if BELLHOP_REDIS_IMAGE="$image" BELLHOP_REDIS_TOPOLOGY="$topology" BELLHOP_REDIS_TLS="$tls" BELLHOP_REDIS_ACL="$acl" \
      dotnet test --project tests/integration/Bellhop.Redis.Integration.Tests --no-build -c "$configuration" > "$logs/$name.log" 2>&1; then
    tail -3 "$logs/$name.log"
  else
    failed+=("$name")
    tail -30 "$logs/$name.log"
  fi
done

for target in "${hosted[@]}"; do
  IFS='|' read -r name variable topology <<< "$target"
  selected "$name" || continue
  connection="${!variable:-}"
  if [[ -z "$connection" ]]; then
    [[ ${#wanted[@]} -gt 0 ]] && { echo "== $name: $variable is not set"; failed+=("$name"); }
    continue
  fi

  echo "== $name: the conformance suites, $topology, MONITOR off"
  ran=$((ran + 1))
  if BELLHOP_REDIS="$connection" BELLHOP_REDIS_TOPOLOGY="$topology" BELLHOP_REDIS_MONITOR=0 \
      dotnet test --project tests/integration/Bellhop.Redis.Integration.Tests --no-build -c "$configuration" -- --filter-trait "Req=TECH-105" > "$logs/$name.log" 2>&1; then
    tail -3 "$logs/$name.log"
  else
    failed+=("$name")
    tail -30 "$logs/$name.log"
  fi
done

if [[ $ran -eq 0 && ${#failed[@]} -eq 0 ]]; then
  echo "== no target ran"
  exit 1
fi

if [[ ${#failed[@]} -gt 0 ]]; then
  echo "== failed: ${failed[*]} (logs in $logs)"
  exit 1
fi

echo "== every selected target passed (logs in $logs)"
