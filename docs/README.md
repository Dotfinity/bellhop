# Bellhop

**Background jobs for .NET, with the dashboard, retries and alerts already in the box.**

Bellhop is a background-job and scheduling library for .NET 10 and later. You write a job as a plain record and its handler as an ordinary class. Bellhop stores the job, runs it on whichever node is free, retries it when it fails, and shows you all of it on a dashboard that sits behind your application's own authorization.

It is MIT licensed with no paid tier. What Hangfire users install as plugins (dashboard authorization, per-job logs, throttling, a launch page, alerts, HTTP jobs) ships with it.

**[Get started in five minutes](getting-started.md)** · [Concepts](concepts.md) · [Source on GitHub](https://github.com/Dotfinity/bellhop)

> **Status:** 1.0.0-rc.2 is the release candidate of 1.0.0. It removes a few APIs that 1.0.0-rc.1 had, listed in the changelog. Unless the candidate turns up a defect, 1.0.0 follows with no code changes, and the compatibility promises start there. See the [changelog](https://github.com/Dotfinity/bellhop/blob/main/CHANGELOG.md).

## A job is a record and a handler

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/Jobs/SendWelcomeEmail.cs -->
```csharp
// Jobs/SendWelcomeEmail.cs
using Bellhop.Attributes;
using Bellhop.Jobs;

[JobName("send-welcome-email")]            // stable identity; renaming the class is safe
public sealed record SendWelcomeEmail(Guid UserId) : IJob;

public sealed class SendWelcomeEmailHandler(IEmailSender email) : IJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, JobContext ctx, CancellationToken ct)
        => email.SendWelcomeAsync(job.UserId, ct);
}
```

To run it, call `await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));` from any class that takes `IJobClient`.

The job's name is its identity, so renaming the class is safe. The handler is built by dependency injection like any other service. There are no expression trees to serialize and no method names kept as strings.

## What you get

- **Every kind of job.** Fire-and-forget, delayed and recurring jobs, continuations, chains and batches, with retries and backoff, timeouts, cancellation and dead-lettering.
- **Correct on many nodes.** Every claim, recurring trigger and overlap decision is one atomic operation in the store, and a crashed node's jobs are recovered when their leases expire. [Concepts](concepts.md) says exactly what is guaranteed.
- **A dashboard that uses your authorization.** Live updates, per-job logs, tags, throttles, a page to launch jobs from and recurring-job management, behind the ASP.NET Core policies your application already has.
- **The store you already run.** PostgreSQL, SQL Server, SQLite, or Redis and Valkey, plus an in-memory store in the core package.
- **Defaults that need no tuning.** Adaptive polling, push notifications where the store supports them, paced cleanup, and a startup summary that tells you what is running.
- **Nothing fails silently.** Every failure is logged with a stable event id, and OpenTelemetry traces and metrics, health checks and alert rules come with the library.
- **Made to be tested.** `Bellhop.Testing` runs jobs inline with a fake clock, and everything resolves from dependency injection, so tests never fight global state.
- **MIT, all of it.** No paid tier and no runtime licence checks, for every package and every future version.

If you are coming from Hangfire, the [migration guide](migrating-from-hangfire.md) shows each Hangfire call and the Bellhop code it becomes.

## Install

Add the core package and the package of the store that keeps your jobs, and the dashboard if you want it:

```bash
dotnet add package Bellhop --prerelease
dotnet add package Bellhop.PostgreSql --prerelease    # or Bellhop.SqlServer, Bellhop.Sqlite, Bellhop.Redis
dotnet add package Bellhop.Dashboard --prerelease     # optional
```

`--prerelease` is needed while the version is a release candidate. [Getting started](getting-started.md) takes it from there: a web application that runs jobs on PostgreSQL, with the dashboard, in five minutes.

## The documentation

### Learn

- [Getting started](getting-started.md): the five-minute application, from `dotnet new web`.
- [Concepts](concepts.md): at-least-once delivery, leases and the duplicate window, retries and timeouts, misfire, overlap and time zones.
- [HTTP jobs](http-jobs.md): jobs that send one request, the hosts they may reach and the response they store.
- [Masking sensitive values](masking.md): `[Sensitive]` payload members and where their values are hidden.
- [Recipes](recipes.md): locks, a `[Lock]` middleware, a Mediator bridge and a carbon-aware schedule, as samples you copy instead of packages you install.
- [Samples](https://github.com/Dotfinity/bellhop/blob/main/samples/README.md): a web app, a worker service, multi-tenancy, transactional enqueue and tests, each a project that builds with the code.
- [Testing your jobs](testing.md): the Bellhop.Testing harness, its fake clock and inline execution.
- [Migrating from Hangfire](migrating-from-hangfire.md): each Hangfire call and the Bellhop code it becomes.

### Run it in production

- [Running in production](production.md): where to start, with a line on each page below.
- [Health checks](health-checks.md): the readiness check and what it reports.
- [The dashboard's access rules](dashboard-access.md): view and operate permissions, basic authentication and API keys.
- [The dashboard](dashboard.md): its pages, launching jobs and managing recurring jobs.
- [Alerts](alerts.md): notification rules, channels and cooldowns.
- [Prometheus](prometheus.md): exporting Bellhop's metrics in two lines.

### Storage

- [Choosing a store](stores/README.md): the four stores side by side.
- [The PostgreSQL store](stores/postgresql.md): its schema, migration and permissions, server settings and upgrades.
- [The SQL Server store](stores/sql-server.md): its schema, server settings and upgrades.
- [The SQLite store](stores/sqlite.md): one node per file, its database file and upgrades.
- [The Redis store](stores/redis.md): what it can lose, the durable servers, and why it has no transactional enqueue.
- [After a Redis reset](stores/redis-reset.md): how a reset is detected, what it may have lost and how to acknowledge it.
- [Sharing a store between applications](stores/sharing-a-store.md): namespaces, and what applications on one store share.

### Look things up

- [Option reference](options.md): every option with its default and when to change it.
- [Event ids](event-ids.md): every event Bellhop logs, for filters and alerts.
- [Diagnostics](diagnostics.md): the analyzers' warnings and the ids of deprecated APIs.
- [Redis key layout](redis-key-layout.md): the keys the Redis store keeps, its layout version and its commands.
- [Redis script rules](redis-scripts.md): the rules every script of the Redis store follows.
- [Upgrading](upgrading/README.md): what an upgrade within a major version promises, and the guide for each major release. The [changelog](https://github.com/Dotfinity/bellhop/blob/main/CHANGELOG.md) has every release.

### Write a store

- [Proving a store with the conformance suite](store-conformance.md): the Bellhop.Storage.Conformance suite and the adapter it needs.
