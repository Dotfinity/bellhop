using AcceptanceM2;
using Bellhop;
using Bellhop.Dashboard.Security;

// The samples' Program.cs with the store and the roles taken from configuration: M2:Store is InMemory, Postgres,
// SqlServer, Sqlite or Redis; M2:Worker=false makes a client-only node; M2:Dashboard=true maps the dashboard;
// M2:Alerts=true adds the alerts registration, whose rules and channels come from configuration.
// M2:Recurring=false declares no recurring job in code, for a node of another namespace on the same store: recurring job
// names are unique across the store. M2:ClockOffset, such as -00:02:00, moves this node's clock that far from the
// machine's, as on a host whose clock is wrong.
// The dashboard, at /jobs: M2:Dashboard:Access is Admins (the default: RequireAuthorization("Admins")), Roles (Admins and
// Operators operate, Viewers view) or None (no requirement, which outside Development fails the start);
// M2:Dashboard:ApiKeys=true adds RequireApiKey(); M2:Dashboard:BasicAuth=true maps a second dashboard at /basic with
// RequireBasicAuth() and RequireApiKey(), its users read from Bellhop:Dashboard:BasicAuth.
var builder = WebApplication.CreateBuilder(args);
builder.AddAcceptanceRun();

var m2 = builder.Configuration.GetSection("M2");
if (m2.GetValue<TimeSpan?>("ClockOffset") is { } offset)
{
    builder.Services.AddSingleton<TimeProvider>(new SkewedClock(offset));
}

string ConnectionString() => builder.Configuration.GetConnectionString("Bellhop")
    ?? throw new InvalidOperationException("Set the connection string ConnectionStrings:Bellhop.");

builder.Services.AddBellhop(bellhop =>
{
    _ = m2["Store"] switch
    {
        "InMemory" => bellhop.UseInMemoryStore(),
        "Postgres" => bellhop.UsePostgres(ConnectionString()),
        "SqlServer" => bellhop.UseSqlServer(ConnectionString()),
        "Sqlite" => bellhop.UseSqlite(ConnectionString()),
        "Redis" => bellhop.UseRedis(ConnectionString()),
        var other => throw new InvalidOperationException($"M2:Store is \"{other}\", not one of InMemory, Postgres, SqlServer, Sqlite and Redis."),
    };
    bellhop.AddJobsFromAssemblyContaining<PlainStep>();
    if (m2.GetValue("Recurring", defaultValue: true))
    {
        bellhop.AddRecurring<Tick>("m2-tick", "@every 00:00:02");
    }

    bellhop.AddHttpJobs();
    if (m2.GetValue("Worker", defaultValue: true))
    {
        bellhop.AddWorker();
    }
    else
    {
        bellhop.AddClient();
    }

    if (m2.GetValue("Alerts", defaultValue: false))
    {
        bellhop.AddAlerts();
    }
});
builder.Services.AddHealthChecks().AddBellhopHealthCheck();
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));

var app = builder.Build();

if (m2.GetValue("Dashboard", defaultValue: false))
{
    var settings = m2.GetSection("Dashboard");
    var dashboard = app.MapBellhopDashboard("/jobs");
    _ = settings["Access"] switch
    {
        null or "Admins" => dashboard.RequireAuthorization("Admins"),
        "Roles" => dashboard.RequireRole(DashboardPermission.Operate, "Admins", "Operators").RequireRole(DashboardPermission.View, "Viewers"),
        "None" => dashboard,
        var other => throw new InvalidOperationException($"M2:Dashboard:Access is \"{other}\", not one of Admins, Roles and None."),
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
