# Running in production

What to set up before Bellhop runs in production, a page for each part:

- [Health checks](health-checks.md): the readiness check, what makes a node Degraded or Unhealthy, and what the Redis store reports after a reset.
- [The dashboard's access rules](dashboard-access.md): view and operate permissions from your application's authorization, basic authentication, and API keys for scripts.
- [The dashboard](dashboard.md): its lists, the job page, the nodes, tags and throttles pages, launching jobs and recurring jobs.
- [The SQL stores](sql-stores.md): PostgreSQL, SQLite and SQL Server, and sharing a store between applications.
- [Alerts](alerts.md): notification rules, channels, cooldowns, templates and delivery.
- [Prometheus](prometheus.md) and [event ids](event-ids.md): the metrics to export and the log events to filter and alert on.
