# Health checks

Bellhop adds a health check that reports the node Healthy, Degraded or Unhealthy. This page covers mapping the check to a readiness probe, what makes it report each status, `MinNodesAlive`, securing the probes, and what the Redis store adds to the check.

Add the check to your application's health checks:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-registration -->
```csharp
builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);
```

## Map it to readiness, not liveness

A database outage must not take your application down. While the store cannot be reached the node keeps retrying, the host keeps running, and the check reports Unhealthy.

An orchestrator that restarts on a failed liveness probe would restart the pod in a loop for as long as the outage lasts. One that takes the pod out of readiness waits:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-endpoints -->
```csharp
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
// Liveness runs no check, so a store outage never restarts the pod.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
```

ASP.NET Core's health endpoints answer Degraded with 200, so readiness fails only while the node is Unhealthy.

## What the check reports

The check reports Unhealthy while:

- the node is still starting;
- the store does not answer, or its schema is not one this version runs on;
- a worker node's loops have stopped or keep failing.

It reports Degraded while:

- jobs wait longer than `SchedulingLagThreshold` (60 seconds) to be claimed;
- failures and dead letters on this node pass their thresholds.

After an Unhealthy run, the first passing run reports Degraded. The node reports Healthy again only after `HealthyAfterPasses` (3) passing runs in a row.

[`MinNodesAlive`](#minnodesalive) can also make worker nodes Unhealthy. The Redis store also reports Degraded [when its memory fills](#the-redis-store-memory-and-persistence) and [after a reset](#the-redis-store-after-a-reset).

## `MinNodesAlive`

> **`MinNodesAlive` fails every worker node at the same moment.** Use it for alerting or readiness, never for liveness.

With `Bellhop:MinNodesAlive` above its default of 1, each worker node reports Unhealthy while fewer worker nodes than that have sent a heartbeat within `NodeLostAfter` (5 minutes). They all see the same count, so they all fail together: an orchestrator that restarts on Unhealthy restarts the whole cluster at once.

Nodes that only enqueue (`AddClient`) never evaluate it, so a lost worker never takes a web API out of readiness.

## Securing the probes

- The check's description names only exception types, but the result carries the exception. Keep the default response writer on probes that anyone can reach, since a writer that serializes the entries would publish exception messages.
- Each readiness probe reads the store, so restrict the probes to your orchestrator where you can (for example with `RequireHost` on a management port).

## The Redis store: memory and persistence

On the Redis store, every result also carries:

- the server's persistence mode (`redis.persistence`: `aof`, `snapshot-or-none` or `unknown`);
- when INFO gives them, its `redis.used_memory` and `redis.maxmemory` in bytes.

The check reports Degraded while used_memory is above `MemoryDegradedShare` (0.8, set in `UseRedis`) of maxmemory, so you hear of it before the server refuses writes. On a server with no maxmemory (0), the check never reports Degraded for memory.

## The Redis store after a reset

The Redis store detects that its data was reset, as after `FLUSHALL`, a restore from an older copy or a failover to a lagging replica. Worker nodes then pause claims for one `LeaseDuration` while the store reconciles. Settings made at runtime may have been lost, so the check reports Degraded until an operator acknowledges the reset on the dashboard.

The check reports Degraded:

- while the store reconciles, for one `LeaseDuration` (60 seconds);
- on every node that uses the store, worker or not, until an operator acknowledges the reset, long after the reconciliation has ended. The result carries the reset's time in `redis.unacknowledged_reset`.

[After a Redis reset](stores/redis-reset.md) covers how a reset is detected, the pause, what may have been lost and how to acknowledge it.

## Next steps

- [Option reference](options.md): `SchedulingLagThreshold`, `HealthyAfterPasses`, `MinNodesAlive` and the failure and dead-letter thresholds.
- [Alerts](alerts.md): notification rules for dead letters, backlogs and lost nodes.
- [Event ids](event-ids.md): the log events to filter and alert on.
