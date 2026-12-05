using Bellhop;
using Bellhop.BuildTooling.Sample;
using Microsoft.EntityFrameworkCore;

var recorder = new Recorder(Environment.GetEnvironmentVariable(Recorder.FileVariable));

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddProvider(new RecordingLoggerProvider(recorder));
builder.Services.AddOpenApi();
builder.Services.AddDbContext<SampleDbContext>(options => options.UseInMemoryDatabase("sample"));
builder.Services.AddBellhop(bellhop =>
{
    recorder.Write("bellhop configured");
    bellhop.UseStore(_ => new RecordingJobStore(recorder)).AddWorker();
});

var app = builder.Build();
app.MapOpenApi();
app.MapGet("/ping", () => "pong");

if (Environment.GetEnvironmentVariable("BELLHOP_SAMPLE_STOP_WHEN_STARTED") == "1")
{
    app.Lifetime.ApplicationStarted.Register(app.Lifetime.StopApplication);
}

app.Run();
