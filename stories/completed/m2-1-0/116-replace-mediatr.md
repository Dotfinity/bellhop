# ST-116 — Replace MediatR with Mediator in the bridge recipe

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** chore

## Context

The docs recipe for NFR-29 compiled against MediatR 12.5.0, the last Apache-2.0 release; MediatR 13 and later are commercially licensed. Dependabot opened a PR to 15.0.0 on 2026-12-05. A docs sample pinned to a frozen release of a commercial library steers readers to it, so on 2026-12-06 the owner chose to move the recipe to Mediator (martinothamar/Mediator, MIT, source-generated). MediatR was the only dependency that had gone commercial; FluentAssertions was already replaced by AwesomeAssertions.

## Acceptance criteria

- No project references MediatR; the recipe's snippets compile against Mediator.Abstractions and Mediator.SourceGenerator 3.0.2.
- The recipe page shows the request, its handler, the bridge middleware and the registration, in sync with the snippets.
- The bridge tests prove the same four behaviours as before: a request runs through its handler and the job succeeds, the guard handler fails the job without the bridge, a throwing handler fails the attempt and it is retried, and the recipe's own registration runs a request end to end.
- NFR-29 names a Mediator bridge.
- Dependabot no longer proposes bumps of the deliberately pinned Microsoft.CodeAnalysis.CSharp.

## Notes

Status: done (2026-12-06)

### Decisions

- **Mediator, not a library-free bridge.** The recipe stays a working example against a real mediator. The page says the same bridge works against MediatR's `ISender` and `IBaseRequest` for readers who use MediatR.
- **The generator runs in the snippets project only.** Mediator's generator must run in one project per application. The snippets project holds the recipe's registration, so it references the generator with `PrivateAssets="all"`; the docs tests call the `AddMediator` it generates through their project reference.
- **The bridge sends `ctx.Job` through `ISender.Send(object, CancellationToken)`.** Mediator has the non-generic overload, so the bridge needs no reflection or cast, and `IBaseRequest` is the marker for the registration predicate and the guard handler's constraint, as before.
- **Roslyn pin ignored by Dependabot.** `Microsoft.CodeAnalysis.CSharp` stays at 5.0.0 so every .NET 10 SDK loads the analyzers; Dependabot's PR to 5.12.0 is closed and the package is on its ignore list.
- Completed stories that mention MediatR (ST-035, ST-053) are left as history.
