# Samples

Small applications that show Bellhop the way an application uses it. Each one builds with every commit, in the same build as the packages, so a sample never shows an API that no longer exists. They reference the packages' projects under `src/` where your application references the NuGet packages (`dotnet add package Bellhop.PostgreSql --prerelease`, and so on), and take package versions from the repository's `Directory.Packages.props`: give your own project file the versions.

| Sample | What it shows | Store |
|---|---|---|
| [Bellhop.Samples.WebApp](Bellhop.Samples.WebApp/) | A web API that enqueues jobs and serves the dashboard, but runs none: `AddClient()`, a unique key per order, the dashboard behind an authorization policy, and Bellhop's health check on readiness, not liveness | PostgreSQL |
| [Bellhop.Samples.Worker](Bellhop.Samples.Worker/) | The worker service that runs the web API's jobs: `AddWorker()` in a generic host, with the host's shutdown timeout above Bellhop's | PostgreSQL |
| [Bellhop.Samples.Jobs](Bellhop.Samples.Jobs/) | The jobs both share: a job, its handler and a recurring job, in a library both reference | |
| [Bellhop.Samples.MultiTenancy](Bellhop.Samples.MultiTenancy/) | Multi-tenancy: the endpoint tags each job with its tenant (`tenant:acme`), and an execution middleware, [`TenantMiddleware`](Bellhop.Samples.MultiTenancy/Tenancy/TenantMiddleware.cs), restores the tenant from that tag before the handler runs, and fails a job that has none | SQLite |
| [Bellhop.Samples.TransactionalEnqueue](Bellhop.Samples.TransactionalEnqueue/) | Transactional enqueue: an order and the job that ships it are saved in one EF Core transaction with `dbContext.EnqueueAsync`, so neither exists without the other | PostgreSQL |
| [Bellhop.Samples.Tests](Bellhop.Samples.Tests/) | Testing jobs with the `Bellhop.Testing` harness: handlers, retries, a recurring job on a fake clock, the tenant middleware and an endpoint's unique key, in memory | in-memory |
| [Bellhop.Samples.IntegrationTests](Bellhop.Samples.IntegrationTests/) | Integration tests against real databases started by [Testcontainers](https://testcontainers.com/): jobs run, and jobs created in a committed or rolled-back transaction, on PostgreSQL and SQL Server, and the EF Core path on PostgreSQL | PostgreSQL, SQL Server |

## Running them

The PostgreSQL samples read the connection string `ConnectionStrings:Default` from configuration. Set it with user secrets while you develop; the web API and the worker service share theirs, so they use one database:

```bash
cd samples/Bellhop.Samples.WebApp
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Database=orders;Username=orders;Password=<your password>"
dotnet run
```

Run the worker service beside it with `dotnet run` in `samples/Bellhop.Samples.Worker`, then confirm an order:

```bash
curl -X POST "http://localhost:<port>/orders/3f2504e0-4f89-11d3-9a0c-0305e82c3301/confirmation"
```

The multi-tenancy sample needs no server: `dotnet run` in its folder keeps its jobs in `jobs.db` beside it, and `curl -X POST "http://localhost:<port>/tenants/acme/order-report"` enqueues a report for the tenant `acme`.

The harness tests run with every build of the repository. The integration tests start Docker containers, so the repository's own `dotnet test` of the solution builds them but skips them, and a CI job of their own runs them. To run them yourself, with Docker running:

```bash
BELLHOP_SAMPLES_CONTAINERS=1 dotnet test --project samples/Bellhop.Samples.IntegrationTests
```

In a project of your own they run with a plain `dotnet test`: the variable only exists in this repository's build.
