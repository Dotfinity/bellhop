# ST-112 — Record the namespace changes and move the release baseline

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-106, ST-107, ST-108, ST-109, ST-110, ST-111 · **Kind:** release

## Context

ST-106 to ST-111 move public types into new namespaces before rc.1. Users need them in the changelog. The API compatibility check compares each package with `BellhopReleaseBaseline` (0a74904c), so every moved public type fails it. Moving the baseline is the release owner's decision, and the owner made it by approving the reorganization on 2026-12-05. A commit can't name itself as the baseline, so the baseline moves in its own `build:` commit after each merge to main that changes a public namespace.

## Acceptance criteria

- The CHANGELOG's 1.0.0 entry lists every public type whose namespace changed (old → new full name, taken from ST-106, ST-107, ST-109, ST-110 and ST-111's Notes), the logger categories that change with them, and that a filter on the `Bellhop` prefix still matches.
- `docs/` (`store-conformance.md`, `production.md`, `README.md` and any other page that names a moved type or namespace) and the samples use the new namespaces.
- `BellhopReleaseBaseline` in `src/Directory.Build.props` names main's last public-API commit of the reorganization, and the changelog says why it moved from 0a74904c.
- The API compatibility tests, the docs tests and the gate pass.

## Notes

Status: not started
