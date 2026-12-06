# ST-120 — Docs written for the reader, without the test citations

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-119 · **Kind:** docs

## Context

ST-119 restructured the pages under `docs/` for scanning but kept every "Proved by" test citation, collapsed, because `CitedTestsTests` required one in each section of the concepts page. On 2026-12-06 the owner asked for the pages to be improved with the technical-writer skill and for the test citations to go: a reader of the docs does not need the names of the tests behind a claim.

The owner chose, the same day: polish plus restructure (content may move between pages), every kind of test-proof text removed, `CitedTestsTests` deleted, and British spelling throughout.

## Acceptance criteria

- No page cites a test as proof of a claim. What a reader acts on stays: the testing page, the conformance suite's page, advice about the reader's own tests, and which server versions are tested.
- HTTP jobs, masking, the Redis reset and the Redis script rules each have a page of their own, in the sidebar and in the index of `docs/README.md`; links that named their old sections still land.
- Every page opens by saying what it covers and ends with where to go next; a task with ordered steps is a numbered list.
- One term per concept and one spelling (British) across the pages.
- No page states less than it did, other than the test citations.
- The docs tests pass and `zensical build --clean --strict` builds with no warnings.

## Notes

Status: in progress.

### Decisions

- **The cited tests are cut.** This reverses ST-119's "collapsed, not cut". `CitedTestsTests` is deleted with them; NFR-25 asks for the concepts page and its sections, not for citations, and stays covered by the tests of `Bellhop.Docs.Integration.Tests` that carry its trait.
