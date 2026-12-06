# Bellhop documentation

Start with [getting started](getting-started.md): a web application that runs jobs on PostgreSQL, with the dashboard, in five minutes.

1. [Getting started](getting-started.md)
2. [Concepts](concepts.md): at-least-once delivery, leases and the duplicate window, retries and timeouts, misfire, overlap and time zones
3. [Recipes](recipes.md): locks, a `[Lock]` middleware, a Mediator bridge and a carbon-aware schedule, as samples rather than packages
4. [Samples](https://github.com/Dotfinity/bellhop/blob/main/samples/README.md): a web app, a worker service, multi-tenancy, transactional enqueue and tests, each a project that builds with the code
5. [Option reference](options.md): every option with its default and when to change it
6. [Prometheus](prometheus.md): exporting Bellhop's metrics in two lines
7. [Running in production](production.md): health checks, the dashboard's access rules and PostgreSQL
8. [Testing your jobs](testing.md): the Bellhop.Testing harness
9. [Migrating from Hangfire](migrating-from-hangfire.md): each Hangfire call and the Bellhop code it becomes
10. [Event ids](event-ids.md): every event Bellhop logs, for filters and alerts
11. [Proving a store with the conformance suite](store-conformance.md): for store authors, the Bellhop.Storage.Conformance suite and the adapter it needs
12. [The Redis store](redis.md): what it can lose, the durable servers, and why it has no transactional enqueue
13. [Redis key layout](redis-key-layout.md): the keys the Redis store keeps, its layout version, script rules and commands
14. [Diagnostics](diagnostics.md): the analyzers' warnings and the ids of deprecated APIs
15. [Upgrading](upgrading/README.md): what an upgrade within a major version promises, and the guide for each major release; the [changelog](https://github.com/Dotfinity/bellhop/blob/main/CHANGELOG.md) has every release

## How these pages are kept true

The pages live in the repository and change with the code. Every C# block is copied from a file that the build compiles, under [snippets/](snippets/) or in a test, and named in the comment above the block. A test fails when a block differs from its file, when a C# block names no file, or when a JSON block does not parse, so a page cannot drift from the code it shows. The event id catalogue and the option reference are checked against the code the same way, and the samples build with every commit. Shell commands are not checked, except on the getting-started page: the acceptance run follows that page from `dotnet new web`, with its commands and the files it shows, and runs what it builds.
