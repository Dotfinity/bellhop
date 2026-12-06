# Running in production

What to set up before Bellhop runs in production, a page for each part:

- [Health checks](health-checks.md): the readiness check, and what makes a node Degraded or Unhealthy.
- [The dashboard's access rules](dashboard-access.md): view and operate permissions from your application's authorization, basic authentication, and API keys for scripts.
- [The dashboard](dashboard.md): its lists, the job page, the nodes, tags and throttles pages, launching jobs and recurring jobs.
- [Choosing a store](stores/README.md): the PostgreSQL, SQL Server, SQLite and Redis stores, a page for each, and sharing a store between applications.
- [After a Redis reset](stores/redis-reset.md): how a reset is detected, what it may have lost and how to acknowledge it.
- [Alerts](alerts.md): notification rules, channels, cooldowns, templates and delivery.
- [Prometheus](prometheus.md) and [event ids](event-ids.md): the metrics to export and the log events to filter and alert on.
- [Option reference](options.md): every option of every package, with its default and when to change it.
