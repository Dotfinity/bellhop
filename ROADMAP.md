# Roadmap

Bellhop is delivered in three milestones. The full, ordered list of work, and the status of each item, is in [stories/README.md](stories/README.md).

## M1: core preview

The job model and `IJobClient`; the in-memory and PostgreSQL stores; fire-and-forget, delayed and recurring jobs; retries and dead letters; leases and crash recovery; unique keys and queue pauses; OpenTelemetry traces and metrics; the health check; `Bellhop.Testing`; and the first dashboard pages.

Stories: [stories/m1-core-preview/](stories/m1-core-preview/README.md)

## M2: 1.0

SQL Server, SQLite and Redis stores; continuations, chains and batches; concurrency keys; the full dashboard; per-job logs, tags, throttling, launch forms and notifications; EF Core enqueue; analyzers; the store conformance suite; full documentation; and a benchmark.

Stories: [stories/m2-1-0/](stories/m2-1-0/README.md)

## M3: 1.x

Further built-in features, Redis-compatible servers beyond Redis and Valkey, an in-process Garnet test fixture, the CLI tool, an MCP server, Native AOT verification and community stores.

Stories: [stories/m3-1-x/](stories/m3-1-x/README.md)
