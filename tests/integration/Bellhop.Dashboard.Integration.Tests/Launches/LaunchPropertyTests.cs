using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Attributes;
using Bellhop.Dashboard.Launches;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.ScanFixtures.Alpha;
using Bellhop.ScanFixtures.Beta;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Launches;

/// <summary>
/// The launch page's JSON API over random runs, each seeded so a failure names the run to replay: random forms of
/// payload records with [Required], [Range] and [StringLength] create something only when every value passes, and leave
/// the store as it was otherwise; random registrations are offered exactly. Every run also launches without operate
/// permission and on a read-only dashboard, which is refused whatever the values.
/// </summary>
public sealed class LaunchPropertyTests
{
    private const int _formSeeds = 20;
    private const int _submissionsPerSeed = 30;
    private const int _registrationSeeds = 25;

    private static readonly Principal _operator = OperateApi.Operator;

    private static readonly Type[] _alphaJobs = [typeof(AlphaJob), typeof(AlphaReportJob), typeof(AttributedAlphaJob)];

    private static readonly Type[] _betaJobs = [typeof(BetaJob), typeof(CrossAssemblyJob), typeof(BetaPing), typeof(BetaPong)];

    /// <summary>The job types a run may register one by one with AddJob, none carrying any launch attribute or switch.</summary>
    private static readonly IReadOnlyList<(Type Type, Action<BellhopBuilder> Register)> _registerable =
    [
        (typeof(LaunchForm), b => b.AddJob<LaunchForm, NoopHandler<LaunchForm>>()),
        (typeof(SendWelcomeEmail), b => b.AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()),
        (typeof(SendReport), b => b.AddJob<SendReport, NoopHandler<SendReport>>()),
        (typeof(PlainJob), b => b.AddJob<PlainJob, NoopHandler<PlainJob>>()),
        (typeof(BareJob), b => b.AddJob<BareJob, NoopHandler<BareJob>>()),
        (typeof(BlobJob), b => b.AddJob<BlobJob, NoopHandler<BlobJob>>()),
        (typeof(CountJob), b => b.AddJob<CountJob, NoopHandler<CountJob>>()),
        (typeof(OpenJob), b => b.AddJob<OpenJob, NoopHandler<OpenJob>>()),
        (typeof(OrderForm), b => b.AddJob<OrderForm, NoopHandler<OrderForm>>()),
        (typeof(NoteForm), b => b.AddJob<NoteForm, NoopHandler<NoteForm>>()),
    ];

    private static readonly IReadOnlyList<Form> _forms = [new OrderFormDraw(), new NoteFormDraw(), new ShipmentFormDraw()];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Random forms ----

    [Fact]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    public async Task ARandomForm_CreatesSomethingOnlyWhenEveryValuePassesThePayloadsRules_AndARefusedOneLeavesTheStoreAsItWas()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var seed = 1; seed <= _formSeeds; seed++)
        {
            await FormRunAsync(seed, seen);
        }

        var counts = string.Join(", ", seen.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        foreach (var outcome in new[] { "created", "broke a rule", "unreadable", "no operate permission", "read-only", "anonymous" })
        {
            seen.GetValueOrDefault(outcome).Should().BeGreaterThanOrEqualTo(10, "the runs cover each outcome often ({0})", counts);
        }

        foreach (var form in _forms)
        {
            foreach (var outcome in new[] { "created", "broke a rule" })
            {
                seen.GetValueOrDefault($"{form.Name} {outcome}").Should().BeGreaterThanOrEqualTo(5, "every record is both created and refused ({0})", counts);
            }
        }

        foreach (var mode in new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring })
        {
            seen.GetValueOrDefault($"{mode} created").Should().BeGreaterThanOrEqualTo(5, "every mode creates ({0})", counts);
        }
    }

    private static async Task FormRunAsync(int seed, Dictionary<string, int> seen)
    {
        var random = new Random(seed);
        await using var app = await OverviewApp.StartAsync(
            b =>
            {
                b.Services.AddSingleton<IJobSerializer>(LaunchMetadata.Serializer(LaunchMetadata.Reflection));
                b.AddJob<OrderForm, NoopHandler<OrderForm>>().AddJob<NoteForm, NoopHandler<NoteForm>>().AddJob<ShipmentForm, NoopHandler<ShipmentForm>>();
            },
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            environment: "Production");
        await using var readOnly = await OverviewApp.StartAsync(
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).ReadOnly(),
            environment: "Production",
            shared: app);
        var names = app.App.App.Services.GetRequiredService<JobRegistry>();

        for (var i = 1; i <= _submissionsPerSeed; i++)
        {
            var form = _forms[random.Next(_forms.Count)];
            var drawn = form.Draw(random, aimValid: random.Next(3) == 0);
            var mode = new[] { LaunchRequest.Now, LaunchRequest.Schedule, LaunchRequest.Recurring }[random.Next(3)];
            var jobName = names.TryGet(form.Type, out var registration) ? registration.Name : throw new InvalidOperationException(form.Name);
            var body = Body(jobName, drawn.Payload, mode, $"run-{seed}-{i}");
            var (who, node, principal) = random.Next(10) switch
            {
                0 => ("no operate permission", app, OperateApi.Viewer),
                1 => ("read-only", readOnly, _operator),
                2 => ("anonymous", app, Principal.Anonymous),
                _ => ("operator", app, _operator),
            };
            var context = $"seed {seed}, submission {i}: {who} launching {form.Name} with {mode}, {drawn.Payload}";
            var before = await StoreSnapshot.TakeAsync(app.Memory);
            var jobsBefore = await JobsAsync(app);
            var recurringBefore = (await app.Memory.GetRecurringJobsAsync(Ct)).Count;
            var launchesBefore = (await app.Memory.GetLaunchesAsync(DashboardLaunches.Keep, Ct)).Count;

            var (status, answer) = await PostAsync(node, body, principal);

            var outcome = who != "operator" ? who : drawn.Unreadable is not null ? "unreadable" : drawn.Broken.Count > 0 ? "broke a rule" : "created";
            seen[outcome] = seen.GetValueOrDefault(outcome) + 1;
            seen[$"{form.Name} {outcome}"] = seen.GetValueOrDefault($"{form.Name} {outcome}") + 1;
            if (outcome == "created")
            {
                seen[$"{mode} created"] = seen.GetValueOrDefault($"{mode} created") + 1;
                status.Should().Be(HttpStatusCode.OK, "every value passes ({0}); it answered {1}", context, answer);
                var jobs = await JobsAsync(app);
                var recurring = await app.Memory.GetRecurringJobsAsync(Ct);
                (await app.Memory.GetLaunchesAsync(DashboardLaunches.Keep, Ct)).Count.Should().Be(launchesBefore + 1, context);
                string stored;
                if (mode == LaunchRequest.Recurring)
                {
                    jobs.Count.Should().Be(jobsBefore.Count, context);
                    recurring.Count.Should().Be(recurringBefore + 1, context);
                    stored = recurring.Single(r => r.Name == $"run-{seed}-{i}").Payload!;
                }
                else
                {
                    recurring.Count.Should().Be(recurringBefore, context);
                    var created = jobs.Except(jobsBefore).Should().ContainSingle("one job is created ({0})", context).Subject;
                    created.Value.Should().Be(answer.GetProperty("jobId").GetString(), context);
                    stored = (await app.Memory.GetJobAsync(created, Ct))!.Payload;
                }

                Read(form.Type, stored).Should().BeEquivalentTo(Read(form.Type, drawn.Payload), o => o.PreferringRuntimeMemberTypes(), "the payload holds the values sent ({0})", context);
                continue;
            }

            var refusal = who switch
            {
                "anonymous" => HttpStatusCode.Unauthorized,
                "operator" => HttpStatusCode.BadRequest,
                _ => HttpStatusCode.Forbidden,
            };
            status.Should().Be(refusal, "{0}; it answered {1}", context, answer);
            if (outcome == "unreadable")
            {
                Errors(answer).Should().Equal([drawn.Unreadable], "the first value that cannot be read is named ({0}; {1})", context, answer);
            }
            else if (outcome == "broke a rule")
            {
                answer.GetProperty("detail").GetString().Should().Be(DashboardLaunches.PayloadInvalid, context);
                Errors(answer).Should().BeEquivalentTo(drawn.Broken, "each field that breaks a rule is named, and no other ({0}; {1})", context, answer);
            }

            await before.ShouldBeUnchangedAsync(app.Memory, $"a submission that is refused changes nothing ({context})");
        }
    }

    // ---- Random registrations ----

    [Fact]
    [Trait("Req", "INV-304")]
    [Trait("Req", "INV-301")]
    public async Task OverRandomRegistrations_TheLaunchPageOffersEveryRegisteredJobType_AndNothingElse()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var seed = 1; seed <= _registrationSeeds; seed++)
        {
            await RegistrationRunAsync(seed, seen);
        }

        var counts = string.Join(", ", seen.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value}"));
        foreach (var way in new[] { "AddJob", "Alpha scan", "Beta scan", "both scans", "HTTP jobs", "nothing registered" })
        {
            seen.GetValueOrDefault(way).Should().BeGreaterThanOrEqualTo(1, "the runs cover each way of registering ({0})", counts);
        }
    }

    private static async Task RegistrationRunAsync(int seed, Dictionary<string, int> seen)
    {
        var random = new Random(seed);

        // Some runs register nothing at all; the others register each way at a density of their own.
        var nothing = random.Next(8) == 0;
        var density = random.Next(1, 4);
        var chosen = nothing ? [] : _registerable.Where(_ => random.Next(4) < density).ToList();
        var alpha = !nothing && random.Next(2) == 0;
        var beta = !nothing && random.Next(2) == 0;
        var http = !nothing && random.Next(3) == 0;
        var expected = chosen.Select(c => c.Type).ToList();
        if (alpha)
        {
            expected.AddRange(_alphaJobs);
        }

        if (beta)
        {
            expected.AddRange(_betaJobs);
        }

        if (http)
        {
            expected.Add(typeof(HttpRequestJob));
        }

        var context = $"seed {seed}: {string.Join(", ", expected.Select(t => t.Name))}";
        await using var app = await OverviewApp.StartAsync(
            b =>
            {
                foreach (var (_, register) in chosen)
                {
                    register(b);
                }

                if (alpha)
                {
                    b.AddJobsFromAssemblyContaining<AlphaJob>();
                }

                if (beta)
                {
                    b.AddJobsFromAssemblyContaining<BetaJob>();
                }

                if (http)
                {
                    b.AddHttpJobs();
                }
            },
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            environment: "Production");
        var registry = app.App.App.Services.GetRequiredService<JobRegistry>();
        registry.Registrations.Select(r => r.JobType).Should().BeEquivalentTo(expected, "the node registers exactly the chosen types ({0})", context);
        var names = expected.Select(t => registry.TryGet(t, out var r) ? r.Name : throw new InvalidOperationException(t.Name)).Order(StringComparer.Ordinal).ToList();

        using var response = await app.App.GetAsync(TestApp.Path + "/api/launch", OperateApi.Viewer);
        var offered = await Json.ReadAsync(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK, context);
        offered.GetProperty("jobTypes").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Should().Equal(names, "every registered type is offered, by name, and nothing else ({0})", context);
        var before = await StoreSnapshot.TakeAsync(app.Memory);
        foreach (var name in names)
        {
            (await PostAsync(app, Body(name, "{}", LaunchRequest.Now, "unused"), OperateApi.Viewer)).Status
                .Should().Be(HttpStatusCode.Forbidden, "an offered type still needs operate permission to launch ({0})", context);
        }

        foreach (var (type, _) in _registerable.Except(chosen))
        {
            // The name the type has where it is registered.
            var name = new JobRegistry().Register(type, typeof(NoopHandler<>).MakeGenericType(type)).Name;
            var (status, problem) = await PostAsync(app, Body(name, "{}", LaunchRequest.Now, "unused"), _operator);
            (status, problem.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, DashboardLaunches.UnknownJobType), "{0} is not offered ({1})", type.Name, context);
        }

        await before.ShouldBeUnchangedAsync(app.Memory, $"nothing was launched ({context})");
        Count(seen, chosen.Count > 0 ? "AddJob" : null);
        Count(seen, alpha && beta ? "both scans" : alpha ? "Alpha scan" : beta ? "Beta scan" : null);
        Count(seen, http ? "HTTP jobs" : null);
        Count(seen, expected.Count == 0 ? "nothing registered" : null);
    }

    // ---- Helpers ----

    private static void Count(Dictionary<string, int> seen, string? what)
    {
        if (what is not null)
        {
            seen[what] = seen.GetValueOrDefault(what) + 1;
        }
    }

    private static string Body(string jobName, string payload, string mode, string recurringName)
    {
        var body = new JsonObject { ["jobName"] = jobName, ["payload"] = JsonNode.Parse(payload), ["mode"] = mode };
        switch (mode)
        {
            case LaunchRequest.Schedule:
                body["date"] = "2027-01-04";
                body["time"] = "09:00";
                body["timeZone"] = "Europe/Berlin";
                break;
            case LaunchRequest.Recurring:
                body["name"] = recurringName;
                body["schedule"] = "0 9 * * 1";
                body["timeMode"] = "utc";
                break;
        }

        return body.ToJsonString();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(OverviewApp app, string body, Principal principal)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApp.Path + "/api/launch")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        principal.Apply(request);
        using var response = await app.App.Client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);

        // A challenge (401) has no body.
        using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        return (response.StatusCode, document.RootElement.Clone());
    }

    private static List<string> Errors(JsonElement problem) =>
        problem.TryGetProperty("errors", out var errors) ? [.. errors.EnumerateObject().Select(e => e.Name)] : [];

    private static async Task<List<JobId>> JobsAsync(OverviewApp app) =>
        [.. (await app.Memory.QueryJobsAsync(new JobQuery(), new JobIndexPage(JobIndexPage.MaxSize), Ct)).Select(j => j.Id)];

    private static object? Read(Type type, string json) => LaunchMetadata.Serializer(LaunchMetadata.Reflection).Deserialize(json, type);

    // ---- The forms: each draws a payload and works out, from the rules alone, what the server must make of it ----

    /// <summary>
    /// A payload drawn at random: the JSON sent, the paths of the fields that break a rule, and the path of the first
    /// value that cannot be read at all, which fails the whole payload before any rule runs.
    /// </summary>
    private sealed record Drawn(string Payload, IReadOnlyList<string> Broken, string? Unreadable);

    private abstract class Form
    {
        public abstract Type Type { get; }

        public string Name => Type.Name;

        public Drawn Draw(Random random, bool aimValid)
        {
            var payload = new JsonObject();
            var draw = new Drawing(random, aimValid);
            Fill(payload, draw, "");
            return new Drawn(payload.ToJsonString(), draw.Broken, draw.Unreadable);
        }

        protected abstract void Fill(JsonObject payload, Drawing draw, string path);
    }

    private sealed class OrderFormDraw : Form
    {
        public override Type Type => typeof(OrderForm);

        protected override void Fill(JsonObject payload, Drawing draw, string path)
        {
            draw.Text(payload, path, "customer", required: true, minLength: 2, maxLength: 8);
            draw.Number(payload, path, "quantity", nullable: false, min: 1, max: 5);
        }
    }

    private sealed class NoteFormDraw : Form
    {
        public override Type Type => typeof(NoteForm);

        protected override void Fill(JsonObject payload, Drawing draw, string path)
        {
            draw.Text(payload, path, "author", required: true, minLength: 0, maxLength: null);
            draw.Text(payload, path, "text", required: false, minLength: 0, maxLength: 4);
            draw.Number(payload, path, "level", nullable: true, min: -3, max: 3);
        }
    }

    private sealed class ShipmentFormDraw : Form
    {
        public override Type Type => typeof(ShipmentForm);

        protected override void Fill(JsonObject payload, Drawing draw, string path)
        {
            switch (draw.Pick(5, valid: [3, 4]))
            {
                case 0:
                    draw.Fail("address");
                    break;
                case 1:
                    payload["address"] = null;
                    draw.Fail("address");
                    break;
                case 2:
                    payload["address"] = "Sofia";
                    draw.Unreadable ??= "address";
                    break;
                default:
                    var address = new JsonObject();
                    payload["address"] = address;
                    draw.Text(address, "address", "city", required: true, minLength: 1, maxLength: 6);
                    draw.Number(address, "address", "zip", nullable: false, min: 1000, max: 9999);
                    break;
            }

            switch (draw.Pick(3, valid: [0, 1, 2]))
            {
                case 0:
                    break;
                case 1:
                    payload["items"] = null;
                    break;
                default:
                    var items = new JsonArray();
                    payload["items"] = items;
                    var count = draw.Random.Next(4);
                    for (var i = 0; i < count; i++)
                    {
                        var item = new JsonObject();
                        items.Add(item);
                        draw.Number(item, $"items[{i}]", "count", nullable: false, min: 1, max: 3);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Draws values for one payload and records what each breaks, judged as the rules judge them: [Required] refuses null
    /// and text of white space only; [StringLength] and [Range] pass null; a member left out is null, or 0 for an int.
    /// </summary>
    private sealed class Drawing(Random random, bool aimValid)
    {
        private const string _letters = "abcdefghij";

        public Random Random { get; } = random;

        public List<string> Broken { get; } = [];

        public string? Unreadable { get; set; }

        /// <summary>One of <paramref name="count"/> choices; one of <paramref name="valid"/> when the drawing aims for a valid payload.</summary>
        public int Pick(int count, int[] valid) => aimValid ? valid[Random.Next(valid.Length)] : Random.Next(count);

        public void Fail(string path)
        {
            if (!Broken.Contains(path, StringComparer.Ordinal))
            {
                Broken.Add(path);
            }
        }

        public void Text(JsonObject parent, string parentPath, string name, bool required, int minLength, int? maxLength)
        {
            var path = Path(parentPath, name);
            string? value;
            switch (Pick(6, valid: [4]))
            {
                case 0:
                    value = null;
                    break;
                case 1:
                    parent[name] = null;
                    value = null;
                    break;
                case 2:
                    parent[name] = "";
                    value = "";
                    break;
                case 3:
                    parent[name] = "  ";
                    value = "  ";
                    break;
                case 4:
                    var length = aimValid
                        ? Random.Next(Math.Max(minLength, required ? 1 : 0), (maxLength ?? 12) + 1)
                        : Random.Next(0, (maxLength ?? 12) + 3);
                    value = new string([.. Enumerable.Range(0, length).Select(_ => _letters[Random.Next(_letters.Length)])]);
                    parent[name] = value;
                    break;
                default:
                    parent[name] = 7;
                    Unreadable ??= path;
                    return;
            }

            var breaks = (required && string.IsNullOrWhiteSpace(value))
                || (value is not null && (value.Length < minLength || (maxLength is { } max && value.Length > max)));
            if (breaks)
            {
                Fail(path);
            }
        }

        public void Number(JsonObject parent, string parentPath, string name, bool nullable, int min, int max)
        {
            var path = Path(parentPath, name);
            long? value;
            switch (Pick(7, valid: [2, 3, 4]))
            {
                case 0:
                    value = nullable ? null : 0;
                    break;
                case 1:
                    parent[name] = null;
                    if (!nullable)
                    {
                        Unreadable ??= path;
                        return;
                    }

                    value = null;
                    break;
                case 2:
                    long[] edges = aimValid ? [min, max] : [min - 1, min, max, max + 1, 0];
                    value = edges[Random.Next(edges.Length)];
                    parent[name] = value;
                    break;
                case 3:
                    value = aimValid ? Random.Next(min, max + 1) : Random.Next(min - 10, max + 11);
                    parent[name] = value;
                    break;
                case 4:
                    // The serializer's web defaults read a number from a string too.
                    value = aimValid ? Random.Next(min, max + 1) : Random.Next(min - 3, max + 4);
                    parent[name] = value.Value.ToString(CultureInfo.InvariantCulture);
                    break;
                case 5:
                    parent[name] = true;
                    Unreadable ??= path;
                    return;
                default:
                    parent[name] = 3_000_000_000L;
                    Unreadable ??= path;
                    return;
            }

            if (value is { } n && (n < min || n > max))
            {
                Fail(path);
            }
        }

        private static string Path(string parent, string name) => parent.Length == 0 ? name : $"{parent}.{name}";
    }
}

/// <summary>A form of two positional members, each with rules.</summary>
[JobName("orders.order-form")]
public sealed record OrderForm(
    [Required][StringLength(8, MinimumLength = 2)] string Customer,
    [Range(1, 5)] int Quantity) : IJob;

/// <summary>A form of properties, two of them nullable.</summary>
public sealed record NoteForm : IJob
{
    [Required]
    public string? Author { get; init; }

    [StringLength(4)]
    public string? Text { get; init; }

    [Range(-3, 3)]
    public int? Level { get; init; }
}

/// <summary>A form with a required nested record and a nullable collection of records.</summary>
public sealed record ShipmentForm([Required] ShipmentAddress? Address, IReadOnlyList<ShipmentItem>? Items) : IJob;

/// <summary>The nested record of <see cref="ShipmentForm"/>.</summary>
public sealed record ShipmentAddress([Required][StringLength(6, MinimumLength = 1)] string City, [Range(1000, 9999)] int Zip);

/// <summary>An item of <see cref="ShipmentForm"/>'s collection.</summary>
public sealed record ShipmentItem([Range(1, 3)] int Count);
