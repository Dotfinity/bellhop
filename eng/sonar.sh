#!/usr/bin/env bash
# Runs a SonarQube analysis of the solution, with the unit tests' coverage, against a local SonarQube Community server
# in Docker, then writes sonar-report.md. The server keeps its data in Docker volumes between runs; the UI is at
# http://localhost:12900 (sign in as admin).
# The first run replaces the server's default admin password with SONAR_ADMIN_PASSWORD, or with a generated one kept
# in artifacts/sonar/admin-password, and caches an analysis token in artifacts/sonar/token for later runs.
# Usage: eng/sonar.sh
set -euo pipefail

cd "$(dirname "$0")/.."
url="${SONAR_HOST_URL:-http://localhost:12900}"
container=bellhop-sonarqube
work=artifacts/sonar
token_file="$work/token"
password_file="$work/admin-password"
scanner=artifacts/tools/dotnet-sonarscanner
mkdir -p -m 700 "$work"

echo "== SonarQube server"
if [ -z "$(docker ps -aq --filter "name=^${container}$")" ]; then
  # The Elasticsearch bootstrap checks want a vm.max_map_count Docker Desktop doesn't set; a local server can skip them.
  docker run -d --name "$container" -p 127.0.0.1:12900:9000 \
    -e SONAR_ES_BOOTSTRAP_CHECKS_DISABLE=true \
    -v bellhop-sonarqube-data:/opt/sonarqube/data \
    -v bellhop-sonarqube-extensions:/opt/sonarqube/extensions \
    -v bellhop-sonarqube-logs:/opt/sonarqube/logs \
    sonarqube:community > /dev/null
elif [ -z "$(docker ps -q --filter "name=^${container}$")" ]; then
  docker start "$container" > /dev/null
fi

for _ in $(seq 1 120); do
  if curl -sf "$url/api/system/status" | grep -q '"status":"UP"'; then
    break
  fi
  sleep 5
done
if ! curl -sf "$url/api/system/status" | grep -q '"status":"UP"'; then
  echo "SonarQube at $url did not come up within 10 minutes; see: docker logs $container" >&2
  exit 1
fi

token_valid() {
  [ -s "$token_file" ] && curl -sf -u "$(cat "$token_file"):" "$url/api/authentication/validate" | grep -q '"valid":true'
}

# A user token, not an analysis one: the report reads the security hotspots, which an analysis token can't.
if ! token_valid; then
  echo "== analysis token"
  password="${SONAR_ADMIN_PASSWORD:-}"
  if [ -z "$password" ] && [ -s "$password_file" ]; then
    password=$(cat "$password_file")
  fi
  if [ -z "$password" ] || ! curl -sf -u "admin:$password" "$url/api/authentication/validate" | grep -q '"valid":true'; then
    # A new server still has the default password, which SonarQube makes you change before anything else. Its policy
    # wants 12 or more characters with upper and lower case, a digit and a symbol.
    if [ -z "$password" ]; then
      password="Bh-$(head -c 18 /dev/urandom | base64 | tr -d '/+=')-9a"
      (umask 077 && printf '%s' "$password" > "$password_file")
    fi
    curl -sf -u admin:admin -X POST "$url/api/users/change_password" \
      --data-urlencode login=admin --data-urlencode previousPassword=admin \
      --data-urlencode "password=$password" > /dev/null ||
      { echo "Could not sign in as admin with SONAR_ADMIN_PASSWORD or $password_file, nor set it from the default" >&2; exit 1; }
  fi
  response=$(curl -sf -u "admin:$password" -X POST "$url/api/user_tokens/generate" \
    --data-urlencode "name=bellhop-sonar-$(date +%s)" --data-urlencode type=USER_TOKEN)
  (umask 077 && sed -n 's/.*"token":"\([^"]*\)".*/\1/p' <<< "$response" > "$token_file")
  token_valid || { echo "SonarQube returned no usable token: $response" >&2; exit 1; }
fi
token=$(cat "$token_file")

echo "== scanner"
dotnet tool update dotnet-sonarscanner --tool-path artifacts/tools > /dev/null

# Coverage files carry a timestamp in their names, so old ones would be read again.
find artifacts/test -name 'coverage.opencover.*.xml' -delete 2> /dev/null || true

echo "== begin analysis"
# Main code is src/ only: the test projects come in as test code through MSBuild, and anything else under the root
# (worktrees, test results, the docs site) would be analysed too. Blame only adds authors and new-code dates, which a
# local report doesn't use, and the scanner's JGit fails to read blobs through git's multi-pack index, so the analysis
# leaves git out.
"$scanner" begin -k:bellhop -n:Bellhop "-d:sonar.host.url=$url" "-d:sonar.token=$token" -d:sonar.scm.disabled=true \
  "-d:sonar.cs.opencover.reportsPaths=artifacts/test/**/coverage.opencover.*.xml" \
  "-d:sonar.inclusions=src/**" "-d:sonar.exclusions=**/node_modules/**,**/dist/**,**/bin/**,**/obj/**"

echo "== build"
# The gate audits dependencies; a new advisory shouldn't stop a code analysis, so this build skips the audit.
dotnet build Bellhop.slnx -c Release --no-incremental -p:NuGetAudit=false

echo "== unit tests with coverage"
# Coverlet's instrumentation adds clock reads to the core's IL, which the left-out test scans for and forbids. A failing
# test is reported but doesn't stop the analysis: the gate is what holds the tests green.
tests_passed=true
bash eng/test-kind.sh unit --no-build -c Release --coverlet --coverlet-output-format opencover \
  --filter-not-method 'Bellhop.Tests.Scheduling.ScheduleTimeZoneTests.CoreAssembly_NeverReadsTheMachinesLocalZoneOrClock' ||
  tests_passed=false

echo "== end analysis"
"$scanner" end "-d:sonar.token=$token"

task_id=$(sed -n 's/^ceTaskId=//p' .sonarqube/out/.sonar/report-task.txt | tr -d '\r')
for _ in $(seq 1 120); do
  status=$(curl -sf -u "$token:" "$url/api/ce/task?id=$task_id" | sed -n 's/.*"status":"\([A-Z_]*\)".*/\1/p')
  case "$status" in
    SUCCESS) break ;;
    FAILED | CANCELED) echo "SonarQube's background task $task_id ended $status; see $url/admin/background_tasks" >&2; exit 1 ;;
  esac
  sleep 5
done
[ "$status" = SUCCESS ] || { echo "SonarQube's background task $task_id is still $status after 10 minutes" >&2; exit 1; }

echo "== report"
SONAR_HOST_URL="$url" SONAR_TOKEN="$token" dotnet run eng/sonar-report.cs -- sonar-report.md
echo "== analysis at $url/dashboard?id=bellhop, summary in sonar-report.md"
if [ "$tests_passed" = false ]; then
  echo "Warning: unit tests failed (see the output above); coverage is from the tests that ran" >&2
fi
