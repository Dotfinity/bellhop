using Bellhop;
using Bellhop.Samples.Jobs;
using Bellhop.Samples.WebApp;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "Set the connection string ConnectionStrings:Default: with `dotnet user-secrets set \"ConnectionStrings:Default\" " +
        "\"Host=localhost;Database=orders;Username=orders;Password=<your password>\"` while you develop, or the " +
        "ConnectionStrings__Default environment variable.");

builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>();
    bellhop.AddClient();                    // enqueue only; Bellhop.Samples.Worker runs the jobs
});
// AddJobsFromAssemblyContaining registers the handlers too, and in Development the container checks that each can be
// built when the app starts, so their services are registered here even though this process never runs a job.
builder.Services.AddSingleton<IOrderNotifier, LoggingOrderNotifier>();
builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);

// Authentication is the application's own: put your scheme and sign-in page here. This cookie has no sign-in page, so it
// sends a signed-out visitor of the dashboard to /Account/Login, which is yours to provide.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));

var app = builder.Build();

app.MapOrderEndpoints();
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");

// Readiness, not liveness: a database outage takes the app out of the load balancer instead of restarting it in a loop.
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

app.Run();
