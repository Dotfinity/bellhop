using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// Over random payloads of declared types with [Sensitive] members at the top, nested, in list elements, in dictionary
/// values and in derived types, holding random printable values, each job is enqueued and run (logging its payload, its
/// values, reporting progress with one, or failing with one) and then opened: a scan of every dashboard response for the
/// job, its captured log and its spans finds none of the values, while the handler received every value. One web
/// application serves the dashboard and a worker node on fake clocks runs the jobs, over one in-memory store, for all
/// cases; each case names its seed.
/// </summary>
[Collection(typeof(ActivityListeners))]
public sealed class SensitivePayloadPropertyTests
{
    private const int Cases = 25;

    // Characters a JSON writer escapes, and letters outside ASCII, so masking by the stored text is put to the test.
    private const string Alphabet = "abcdefghijkmnoprstuvwxy0123456789 -_.\"\\<>&'+%/" + "\u00e9\u00fc\u4e2d";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-124")]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "TECH-97")]
    public async Task OverRandomPayloadsAndValues_NoSensitiveValueAppearsInTheDashboardTheCapturedLogOrTheSpans_AndTheHandlerReceivesEvery()
    {
        using var spans = new RecordingActivityListener();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var plans = new ConcurrentDictionary<string, Plan>(StringComparer.Ordinal);
        var script = new SensitiveScript { Default = (received, ctx, injected, _) => plans[((ShapeJob)received).Label].RunAsync((ShapeJob)received, ctx, injected) };
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b =>
            {
                b.Services.AddSingleton(script);
                b.UseStore(store).AddClient().AddJob<ShapeJob, ShapeJobHandler>();
            },
            recordingStore: false);
        await app.StartAsync();
        await using var worker = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.Services.AddSingleton(script);
            b.AddJob<ShapeJob, ShapeJobHandler>();
        });
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(Cases, async random =>
        {
            var jobs = new List<(JobId Id, ShapeJob Job, List<string> Secrets, List<string> Visible)>();
            for (var i = random.Next(1, 4); i > 0; i--)
            {
                var (secrets, visible) = (new List<string>(), new List<string>());
                var job = Build(random, $"case-{plans.Count}", secrets, visible, seen);
                var plan = new Plan(
                    random.Chance(),
                    random.Chance(),
                    secrets.Count > 0 && random.Chance() ? random.Pick(secrets) : null,
                    secrets.Count > 0 && random.Chance() ? random.Pick(secrets) : null);
                plans[job.Label] = plan;
                Count(seen, plan.FailWith is null ? "succeeded" : "failed with a value");
                Count(seen, plan.ProgressWith is null ? "no progress" : "progress with a value");
                var id = (await worker.Client.EnqueueAsync(job, new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
                jobs.Add((id, job, secrets, visible));
            }

            await Eventually.Async(
                () => jobs.All(j => State(store, j.Id) is JobState.Succeeded or JobState.DeadLettered && spans.ExecutionsOf(j.Id).Count == 1),
                "every job ran once and its execution span ended",
                () => worker.Clock.Advance(worker.PollInterval));

            var all = jobs.SelectMany(j => j.Secrets).ToList();
            foreach (var (id, job, secrets, visible) in jobs)
            {
                script.Received[job.Label].Should().ContainSingle().Which.Should().BeEquivalentTo(
                    job, o => o.PreferringRuntimeMemberTypes(), "the handler receives every value as enqueued");

                var log = (await store.GetJobLogAsync(id, Ct))!;
                SecretScan.Find(LogText(log), all).Should().BeEmpty("the captured log of {0} holds no [Sensitive] value", job.Label);
                foreach (var span in spans.Of(id))
                {
                    SecretScan.Find(RecordingActivityListener.TextOf(span), all).Should().BeEmpty("span {0} of {1} holds no [Sensitive] value", span.DisplayName, job.Label);
                }

                foreach (var path in Paths(app, id))
                {
                    using var response = await app.GetAsync(path);
                    var body = await response.Content.ReadAsStringAsync(Ct);
                    response.StatusCode.Should().Be(HttpStatusCode.OK, path);
                    SecretScan.Find(ResponseTexts.Of(body), all).Should().BeEmpty("GET {0} shows no [Sensitive] value", path);
                }

                var payload = await PayloadAsync(app, id);
                visible.Where(v => !payload.Contains(v, StringComparison.Ordinal)).Should().BeEmpty("the payload of {0} shows its other values", job.Label);
                Regex.Count(payload, "\"\\*\\*\\*\"").Should().Be(secrets.Count, "each [Sensitive] value of {0} is masked once: {1}", job.Label, payload);
            }
        });

        var counts = string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        foreach (var where in new[] { "top", "nested", "list", "dictionary", "derived", "derived in a list", "failed with a value", "progress with a value", "succeeded" })
        {
            seen.GetValueOrDefault(where).Should().BeGreaterThanOrEqualTo(5, "the cases cover each position and outcome ({0})", counts);
        }
    }

    private static ShapeJob Build(Random random, string label, List<string> secrets, List<string> visible, Dictionary<string, int> seen)
    {
        string NewSecret(string where)
        {
            // The marker cannot occur in any other text the run writes, so a hit is a leak.
            var length = random.Next(6, 15);
            var text = new StringBuilder("zq");
            for (var i = 0; i < length; i++)
            {
                text.Append(Alphabet[random.Next(Alphabet.Length)]);
            }

            secrets.Add(text.ToString());
            Count(seen, where);
            return text.ToString();
        }

        string NewVisible(string prefix)
        {
            var text = prefix + random.Next(10_000, 100_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            visible.Add(text);
            return text;
        }

        ShapeInner Inner(string where, int depth) =>
            new(NewVisible("n-"), random.Chance() ? NewSecret(where) : null, depth < 2 && random.Chance() ? Inner("nested", depth + 1) : null);

        ShapeMethod Method(string where) => random.Chance()
            ? new ShapeCard(NewVisible("m-"), NewSecret(where))
            : new ShapeBank(NewVisible("m-"), NewSecret(where), NewVisible("h-"));

        return new ShapeJob(
            label,
            NewVisible("v-"),
            random.Chance() ? NewSecret("top") : null,
            random.Chance() ? Inner("nested", 0) : null,
            random.Chance() ? [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Inner("list", 0))] : null,
            random.Chance() ? Enumerable.Range(0, random.Next(1, 3)).ToDictionary(i => $"k-{i}", _ => Inner("dictionary", 0)) : null,
            random.Chance() ? Method("derived") : null,
            random.Chance() ? [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => Method("derived in a list"))] : null);
    }

    private static void Count(Dictionary<string, int> seen, string what) => seen[what] = seen.GetValueOrDefault(what) + 1;

    private static List<string> Paths(TestApp app, JobId id) =>
        [.. DashboardAccessTests.Classify(app.DashboardEndpoints(), new Dictionary<string, string> { [DashboardJobs.IdParameter] = id.Value })
            .Where(e => e.Method == HttpMethod.Get && !e.Path.EndsWith("/api/events", StringComparison.Ordinal))
            .Select(e => e.Path)
            .Concat([$"{TestApp.Path}/api/jobs?state=deadLettered", $"{TestApp.Path}/api/jobs?name={nameof(ShapeJob)}"])];

    private static async Task<string> PayloadAsync(TestApp app, JobId id)
    {
        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.GetProperty("payload").GetString()!;
    }

    private static JobState State(InMemoryJobStore store, JobId id) => store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()!.State;

    private static string LogText(JobLog log) =>
        string.Join('\n', log.Lines.SelectMany(l => new[] { l.Category, l.Message, l.Exception }.Concat(l.Properties.SelectMany(p => new[] { p.Key, p.Value }))));

    /// <summary>What one job's handler does with its payload.</summary>
    private sealed record Plan(bool LogPayload, bool LogValues, string? ProgressWith, string? FailWith)
    {
        public async Task RunAsync(ShapeJob job, JobContext ctx, ILogger injected)
        {
            if (LogPayload)
            {
                var json = JsonSerializer.Serialize(job);
                SensitiveLines.Payload(ctx.Logger, job);
                SensitiveLines.Text(ctx.Logger, json);
            }

            if (LogValues)
            {
                foreach (var value in Values(job))
                {
                    SensitiveLines.Text(injected, value);
                }
            }

            if (ProgressWith is not null)
            {
                await ctx.ReportProgressAsync(0.5, $"at {ProgressWith}");
            }

            if (FailWith is not null)
            {
                throw new InvalidOperationException($"refused {FailWith}");
            }
        }

        private static IEnumerable<string> Values(ShapeJob job)
        {
            IEnumerable<string?> Inner(ShapeInner? inner) => inner is null ? [] : Inner(inner.Next).Prepend(inner.Secret);
            static string Method(ShapeMethod method) => method switch
            {
                ShapeCard card => card.Number,
                ShapeBank bank => bank.Iban,
                _ => throw new InvalidOperationException("an unknown method"),
            };

            IEnumerable<string?> values =
            [
                job.Top,
                .. Inner(job.Inner),
                .. (job.Items ?? []).SelectMany(Inner),
                .. (job.ByKey?.Values ?? Enumerable.Empty<ShapeInner>()).SelectMany(Inner),
                .. job.Method is null ? [] : new[] { Method(job.Method) },
                .. (job.Methods ?? []).Select(Method),
            ];
            return values.OfType<string>();
        }
    }
}

public sealed record ShapeJob(
    string Label,
    string Name,
    [Sensitive] string? Top,
    ShapeInner? Inner,
    List<ShapeInner>? Items,
    Dictionary<string, ShapeInner>? ByKey,
    ShapeMethod? Method,
    List<ShapeMethod>? Methods) : IJob;

public sealed record ShapeInner(string Note, [property: Sensitive] string? Secret, ShapeInner? Next);

[JsonDerivedType(typeof(ShapeCard), "card")]
[JsonDerivedType(typeof(ShapeBank), "bank")]
public abstract record ShapeMethod(string Label);

public sealed record ShapeCard(string Label, [Sensitive] string Number) : ShapeMethod(Label);

public sealed record ShapeBank(string Label, [property: Sensitive] string Iban, string Holder) : ShapeMethod(Label);

public sealed class ShapeJobHandler(SensitiveScript script, ILogger<SensitiveScript> injected) : IJobHandler<ShapeJob>
{
    public Task HandleAsync(ShapeJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, job, ctx, injected, ct);
}
