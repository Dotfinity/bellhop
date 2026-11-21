// Program.cs
using Bellhop;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(builder.Configuration.GetConnectionString("Default")!);
    bellhop.AddJobsFromAssemblyContaining<Program>();
    bellhop.AddWorker();                    // run jobs in this process; also provides IJobClient
});
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));
builder.Services.AddApplicationServices();  // your application's own, in Application/ApplicationSetup.cs

var app = builder.Build();
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");
app.MapApplicationEndpoints();
app.Run();
