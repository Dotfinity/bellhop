using AcceptanceScenarios;
using Bellhop;
using Bellhop.Dashboard.Security;

// The samples' Program.cs with the store and the roles taken from configuration: Scenario:Store is InMemory, Postgres,
// SqlServer, Sqlite or Redis; Scenario:Worker=false makes a client-only node; Scenario:Dashboard=true maps the
// dashboard; Scenario:Alerts=true adds the alerts registration, whose rules and channels come from configuration.
// Scenario:Recurring=false declares no recurring job in code, for a node of another namespace on the same store:
// recurring job names are unique across the store. Scenario:ClockOffset, such as -00:02:00, moves this node's clock
// that far from the machine's, as on a host whose clock is wrong.
// The dashboard, at /jobs: Scenario:Dashboard:Access is Admins (the default: RequireAuthorization("Admins")), Roles
// (Admins and Operators operate, Viewers view) or None (no requirement, which outside Development fails the start);
// Scenario:Dashboard:ApiKeys=true adds RequireApiKey(); Scenario:Dashboard:BasicAuth=true maps a second dashboard at
// /basic with RequireBasicAuth() and RequireApiKey(), its users read from Bellhop:Dashboard:BasicAuth.
var builder = WebApplication.CreateBuilder(args);
builder.AddAcceptanceRun();

var scenario = builder.Configuration.GetSection("Scenario");
if (scenario.GetValue<TimeSpan?>("ClockOffset") is { } offset)
{
    builder.Services.AddSingleton<TimeProvider>(new SkewedClock(offset));
}

string ConnectionString() => builder.Configuration.GetConnectionString("Bellhop")
    ?? throw new InvalidOperationException("Set the connection string ConnectionStrings:Bellhop.");

builder.Services.AddBellhop(bellhop =>
{
    _ = scenario["Store"] switch
    {
        "InMemory" => bellhop.UseInMemoryStore(),
        "Postgres" => bellhop.UsePostgres(ConnectionString()),
        "SqlServer" => bellhop.UseSqlServer(ConnectionString()),
        "Sqlite" => bellhop.UseSqlite(ConnectionString()),
        "Redis" => bellhop.UseRedis(ConnectionString()),
        var other => throw new InvalidOperationException($"Scenario:Store is \"{other}\", not one of InMemory, Postgres, SqlServer, Sqlite and Redis."),
    };
    bellhop.AddJobsFromAssemblyContaining<PlainStep>();
    if (scenario.GetValue("Recurring", defaultValue: true))
    {
        bellhop.AddRecurring<Tick>("scenario-tick", "@every 00:00:02");
    }

    bellhop.AddHttpJobs();
    if (scenario.GetValue("Worker", defaultValue: true))
    {
        bellhop.AddWorker();
    }
    else
    {
        bellhop.AddClient();
    }

    if (scenario.GetValue("Alerts", defaultValue: false))
    {
        bellhop.AddAlerts();
    }
});
builder.Services.AddHealthChecks().AddBellhopHealthCheck();
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));

var app = builder.Build();

if (scenario.GetValue("Dashboard", defaultValue: false))
{
    var settings = scenario.GetSection("Dashboard");
    var dashboard = app.MapBellhopDashboard("/jobs");
    _ = settings["Access"] switch
    {
        null or "Admins" => dashboard.RequireAuthorization("Admins"),
        "Roles" => dashboard.RequireRole(DashboardPermission.Operate, "Admins", "Operators").RequireRole(DashboardPermission.View, "Viewers"),
        "None" => dashboard,
        var other => throw new InvalidOperationException($"Scenario:Dashboard:Access is \"{other}\", not one of Admins, Roles and None."),
    };
    if (settings.GetValue("ApiKeys", defaultValue: false))
    {
        dashboard.RequireApiKey();
    }

    if (settings.GetValue("BasicAuth", defaultValue: false))
    {
        app.MapBellhopDashboard("/basic").RequireBasicAuth().RequireApiKey();
    }
}

app.Run();
