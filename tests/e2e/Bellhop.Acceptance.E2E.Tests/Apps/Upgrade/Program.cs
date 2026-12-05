using AcceptanceUpgrade;
using Bellhop;

// A worker service on the store Upgrade:Store names (Postgres, SqlServer, Sqlite or Redis). Upgrade:Worker=false makes
// it a client-only node, which runs nothing and sends no heartbeat. Upgrade:RouteLater=false leaves RoutedLater without
// a handler, so a worker node of that configuration lists no handler for its name and leaves it Unroutable.
var builder = Host.CreateApplicationBuilder(args);
var upgrade = builder.Configuration.GetSection("Upgrade");
var connectionString = builder.Configuration.GetConnectionString("Bellhop")
    ?? throw new InvalidOperationException("ConnectionStrings:Bellhop is not set.");
builder.Services.AddBellhop(bellhop =>
{
    _ = upgrade["Store"] switch
    {
        "Postgres" => bellhop.UsePostgres(connectionString),
        "SqlServer" => bellhop.UseSqlServer(connectionString),
        "Sqlite" => bellhop.UseSqlite(connectionString),
        "Redis" => bellhop.UseRedis(connectionString),
        var other => throw new InvalidOperationException($"Upgrade:Store is \"{other}\", not one of Postgres, SqlServer, Sqlite and Redis."),
    };
    bellhop.AddJob<PlainStep, PlainStepHandler>();
    bellhop.AddJob<HoldsFirstAttempt, HoldsFirstAttemptHandler>();
    bellhop.AddJob<FailsFirstAttempt, FailsFirstAttemptHandler>();
    bellhop.AddJob<GivesUp, GivesUpHandler>();
    if (upgrade.GetValue("RouteLater", defaultValue: true))
    {
        bellhop.AddJob<RoutedLater, RoutedLaterHandler>();
    }

    if (upgrade.GetValue("Worker", defaultValue: true))
    {
        bellhop.AddWorker();
    }
    else
    {
        bellhop.AddClient();
    }
});

builder.Services.AddSingleton<UpgradeCommands>();
builder.Services.AddHostedService<StdinCommands>();

builder.Build().Run();
