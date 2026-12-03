using Bellhop;
using Bellhop.Samples.Jobs;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "Set the connection string ConnectionStrings:Default: with `dotnet user-secrets set \"ConnectionStrings:Default\" " +
        "\"Host=localhost;Database=orders;Username=orders;Password=<your password>\"` while you develop, or the " +
        "ConnectionStrings__Default environment variable.");

builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<SendOrderConfirmation>();
    bellhop.AddWorker();
});
builder.Services.AddSingleton<IOrderNotifier, LoggingOrderNotifier>();

// A few seconds more than Bellhop's ShutdownTimeout (30 seconds), so running jobs get all of it to finish before the host
// stops waiting; a host that stops first makes the worker hand its jobs back at once.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(35));

builder.Build().Run();
