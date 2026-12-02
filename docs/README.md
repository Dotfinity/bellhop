# Bellhop documentation

Start with [getting started](getting-started.md): a web application that runs jobs on PostgreSQL, with the dashboard, in five minutes.

1. [Getting started](getting-started.md)
2. [Concepts](concepts.md): at-least-once delivery, leases and the duplicate window, retries and timeouts, misfire, overlap and time zones
3. [Recipes](recipes.md): locks, a `[Lock]` middleware, a MediatR bridge and a carbon-aware schedule, as samples rather than packages
4. [Prometheus](prometheus.md): exporting Bellhop's metrics in two lines
5. [Running in production](production.md): health checks, the dashboard's access rules and PostgreSQL
6. [Testing your jobs](testing.md): the Bellhop.Testing harness
7. [Event ids](event-ids.md): every event Bellhop logs, for filters and alerts
8. [Proving a store with the conformance suite](store-conformance.md): for store authors, the Bellhop.Storage.Conformance suite and the adapter it needs
9. [Redis key layout](redis-key-layout.md): the keys the Redis store keeps, its layout version, script rules and commands

## How these pages are kept true

The pages live in the repository and change with the code. Every C# block is copied from a file that the build compiles, under [snippets/](snippets/) or in a test, and named in the comment above the block. A test fails when a block differs from its file, when a C# block names no file, or when a JSON block does not parse, so a page cannot drift from the code it shows. The event id catalogue is checked against the code the same way. Shell commands are not checked, except on the getting-started page: the acceptance run follows that page from `dotnet new web`, with its commands and the files it shows, and runs what it builds.
