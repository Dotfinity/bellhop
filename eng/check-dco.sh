#!/usr/bin/env bash
# Fails unless every commit in base..head, merges included, has a "Signed-off-by:" trailer carrying
# its author's email (https://developercertificate.org). `git commit -s` adds it.
# Usage: eng/check-dco.sh <base-sha> <head-sha>
set -euo pipefail

if [ $# -ne 2 ]; then
  echo "usage: $0 <base-sha> <head-sha>" >&2
  exit 2
fi

base="$1"
head="$2"
missing=0
checked=0

for sha in $(git rev-list "$base..$head"); do
  checked=$((checked + 1))
  email="$(git show -s --format='%ae' "$sha")"

  if [ -n "$email" ] && git show -s --format='%(trailers:key=Signed-off-by,valueonly)' "$sha" | grep -qiF "<$email>"; then
    continue
  fi

  missing=$((missing + 1))
  echo "::error::Commit $(git show -s --format='%h %s' "$sha") has no DCO sign-off from its author <$email>."
done

if [ "$missing" -gt 0 ]; then
  echo "$missing of $checked commit(s) are not signed off. Sign them with 'git commit -s' (or 'git rebase --signoff $base'); see CONTRIBUTING.md." >&2
  exit 1
fi

echo "All $checked commit(s) are signed off."
