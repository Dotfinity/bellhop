using Bellhop;
using Bellhop.Samples.TransactionalEnqueue;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "Set the connection string ConnectionStrings:Default: with `dotnet user-secrets set \"ConnectionStrings:Default\" " +
        "\"Host=localhost;Database=shop;Username=shop;Password=<your password>\"` while you develop, or the " +
        "ConnectionStrings__Default environment variable.");

// One database for the orders and the jobs, and one container for the context and Bellhop: the job is written by the
// store through the context's transaction.
builder.Services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<ShipOrder>();
    bellhop.AddWorker();                    // this one process enqueues and runs the jobs
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().CreateOrdersTableAsync(app.Lifetime.ApplicationStopping);
}

app.MapOrderEndpoints();
await app.RunAsync();
