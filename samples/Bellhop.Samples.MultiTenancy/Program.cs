using Bellhop;
using Bellhop.Samples.MultiTenancy;
using Bellhop.Samples.MultiTenancy.Tenancy;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<TenantOptions>(builder.Configuration.GetSection(TenantOptions.SectionName));
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UseSqlite("Data Source=jobs.db");   // a file beside the app, so the sample needs no database server
    bellhop.AddTenantReports();
    bellhop.AddWorker();                        // this one process enqueues and runs the jobs
});

var app = builder.Build();
app.MapTenantReportEndpoints();
app.Run();
