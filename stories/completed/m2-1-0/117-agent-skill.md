# ST-117 — An agent skill for using Bellhop

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** docs

## Context

An AI coding agent asked to use Bellhop in an application has only the docs, which it may not read, and its habits from other job libraries, which are wrong here: the 5-minute default timeout, attempts counted including the first, at-least-once delivery, a dashboard that refuses to start unsecured. The repository had no skill, no `AGENTS.md` and no `.agents/` folder. On 2026-12-06 the owner asked for a skill in the repository's `.claude` folder, aliased for other agents.

## Acceptance criteria

- `.claude/skills/bellhop/SKILL.md` teaches an agent to use the packages in an application: the packages, the minimal application, the rules that differ from other job libraries, the analyzer ids and where to read more.
- Three reference files carry the detail the skill points to: the API, hosting and testing.
- Agents that do not read `.claude/` find the skill: `.agents/skills/bellhop/SKILL.md` and a root `AGENTS.md` point to it.
- The README names the skill.
- The docs tests pass with the new markdown files.
- An agent given only the skill writes an application with a job, a handler, an enqueue, a recurring job and a harness test that builds against the packages without Bellhop diagnostics.

## Notes

Status: done (2026-12-06)

### Decisions

- **For application developers' agents, not contributors'.** `CLAUDE.md` already tells an agent how to change this repository; `AGENTS.md` sends contributors there and users to the skill.
- **Tracked by force-add.** `.claude/` is excluded on the owner's machine (`.git/info/exclude`) for its worktrees and agent memory. Only `.claude/skills/bellhop/` is added, with `git add -f`; the exclude is left as it is. An edit to a tracked file is staged by its own path or `git add -u`; adding the folder by name, or a new file in it, needs `-f`.
- **The alias is a pointer, not a copy or a symlink.** `core.symlinks` is false on Windows, where a symlink checks out as a text file holding its target. A copy would need a test to keep the two the same. The stub repeats only the frontmatter, so agents that match skills by description find it, and sends them to the one real file.
- **Code only under `.claude/`.** The docs tests check every markdown file outside `.claude/`, `stories/` and `specs/`, and refuse a C# block with no compiled snippet behind it. `AGENTS.md`, the stub and the README line therefore carry no code. The skill's code is not compile-checked by those tests, so its blocks are copied from `docs/snippets/`, the testing page's test and the transactional-enqueue sample, and kept few.
- **Works copied out of the repository.** The skill names each docs page by its path and by the repository's URL, so it still points somewhere in an application's own repository.
- **Where the docs and the source disagree, the skill follows the source.** Found while writing it, and left for their own change: `concepts.md` writes transactional enqueue as PostgreSQL's alone though SQL Server and SQLite have it; no page shows `AddSource("Bellhop")` for tracing or says that a higher priority runs first; `testing.md` does not mention `JobContext.CreateForTest`; the README lists Garnet, Dragonfly and Kvrocks as Redis-compatible servers though `redis.md` does not support them in 1.0; `production.md` mentions a CLI that is on the roadmap.

### Keeping it true

Nothing fails when the skill goes stale. `AGENTS.md` tells whoever changes the public API, a default or a documented behaviour to update the skill in the same change.
